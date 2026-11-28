using System.Buffers.Binary;
using System.Text;

namespace LethalDupe.Core;

public sealed record ImagePartition(
    int Number,
    PartitionKind Kind,
    ulong Offset,
    ulong Length,
    ulong? UsedBytes,
    string? FileSystem,
    string? Label,
    string? MountPoint);

public sealed record ImageExtent(int PartitionNumber, ulong OffsetWithinPartition, ulong Length, ulong PayloadOffset);

public sealed record ImageContents(
    int SectorSize,
    PartitionTableStyle TableStyle,
    ulong DiskSize,
    string SourceName,
    DateTimeOffset Created,
    bool Smart,
    bool WholeDisk,
    IReadOnlyList<ImagePartition> Partitions,
    IReadOnlyList<ImageExtent> Extents);

public sealed record ImageWriteRequest
{
    public required PhysicalDisk Source { get; init; }
    public required IReadOnlyList<int> SelectedPartitionNumbers { get; init; }
    public required bool WholeDisk { get; init; }
    public required bool SmartCopy { get; init; }
    public required bool AcknowledgeLiveSource { get; init; }
    public required IReadOnlyList<MountedVolume> Mounts { get; init; }
    public string? SystemDrive { get; init; }
}

public sealed record RestoreRequest
{
    public required PhysicalDisk Destination { get; init; }
    public required IReadOnlyList<int> SelectedPartitionNumbers { get; init; }
    public required bool ExpandLastPartition { get; init; }
    public required bool Verify { get; init; }
    public required bool AcknowledgeErase { get; init; }
    public required string ConfirmationText { get; init; }
    public required IReadOnlyList<MountedVolume> Mounts { get; init; }
    public string? SystemDrive { get; init; }
}

public static class DiskImage
{
    public static ReadOnlySpan<byte> Magic => "LDUPEIMG"u8;
    public const int HeaderBytes = 64;
    public const int PartitionRecordBytes = 256;
    public const int ExtentRecordBytes = 32;

    public static ImageContents Write(
        Stream output,
        ImageWriteRequest request,
        IBlockDevice source,
        IOperationLog log,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!output.CanSeek)
            throw new DiskOperationException("The image file must be seekable.");
        if (SourceIsLive(request) && !request.AcknowledgeLiveSource)
        {
            throw new SafetyException(new SafetyReport([
                new SafetyIssue(SafetyCode.LiveSourceNotAcknowledged, "The source disk is in use. Confirm that a live image may be crash-consistent before continuing.")
            ]));
        }

        var partitions = request.WholeDisk
            ? []
            : request.Source.Partitions.Where(p => request.SelectedPartitionNumbers.Contains(p.Number)).OrderBy(p => p.OffsetBytes).ToList();
        if (!request.WholeDisk && partitions.Count == 0)
            throw new DiskOperationException("Select at least one partition to image.");

        var relative = new List<(int Partition, ulong Offset, ulong Length, ulong Source)>();
        if (request.WholeDisk)
        {
            log.Info("Imaging the whole disk sector by sector.");
            relative.Add((-1, 0, request.Source.SizeBytes, 0));
        }
        else
        {
            foreach (var partition in partitions)
            {
                var name = partition.DisplayName;
                string? reason = null;
                List<CopyExtent>? smart = null;
                if (request.SmartCopy && IsNtfs(partition.FileSystem)
                    && NtfsSmartCopy.TryBuildExtents(source, partition.OffsetBytes, partition.LengthBytes, partition.OffsetBytes, out smart, out reason))
                {
                    var bytes = smart!.Aggregate(0UL, (sum, extent) => sum + extent.Length);
                    log.Info($"Smart image {name}: {ByteSize.Format(bytes)} used.");
                    foreach (var extent in smart!)
                    {
                        relative.Add((partition.Number, extent.SourceOffset - partition.OffsetBytes, extent.Length, extent.SourceOffset));
                    }
                }
                else
                {
                    if (request.SmartCopy && IsNtfs(partition.FileSystem))
                        log.Warn($"Smart copy is not available for {name} ({reason}). Imaging it sector by sector.");
                    relative.Add((partition.Number, 0, partition.LengthBytes, partition.OffsetBytes));
                }
            }
        }

        var nameBytes = Encoding.UTF8.GetBytes(request.Source.Model ?? request.Source.Id);
        if (nameBytes.Length > 240)
            nameBytes = nameBytes[..240];
        var namePad = (4 - (nameBytes.Length & 3)) & 3;
        long tables = HeaderBytes + nameBytes.Length + namePad + partitions.Count * PartitionRecordBytes + relative.Count * ExtentRecordBytes;
        var payload = tables;
        var extents = new List<ImageExtent>(relative.Count);
        foreach (var item in relative)
        {
            extents.Add(new ImageExtent(item.Partition, item.Offset, item.Length, (ulong)payload));
            payload += (long)item.Length;
        }

        output.SetLength(0);
        output.Position = 0;
        var header = new byte[HeaderBytes];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), HeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)request.Source.SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)request.Source.TableStyle);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(24), request.Source.SizeBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(32), (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var flags = (request.SmartCopy ? 1u : 0u) | (request.WholeDisk ? 2u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(44), (uint)partitions.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(48), (uint)extents.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(52), (uint)nameBytes.Length);
        var crc = Crc32Util.Compute(header.AsSpan(0, 56));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(56), crc);
        output.Write(header);
        output.Write(nameBytes);
        if (namePad > 0)
            output.Write(new byte[namePad]);

        foreach (var partition in partitions)
            output.Write(PartitionRecord(partition));
        foreach (var extent in extents)
            output.Write(ExtentRecord(extent));

        ulong done = 0;
        ulong total = extents.Aggregate(0UL, (sum, extent) => sum + extent.Length);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ExtentCopier.ChunkBytes);
        try
        {
            for (var i = 0; i < extents.Count; i++)
            {
                var extent = extents[i];
                var sourceOffset = relative[i].Source;
                var remaining = extent.Length;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var take = (int)Math.Min((ulong)ExtentCopier.ChunkBytes, remaining);
                    source.Read(sourceOffset, buffer.AsSpan(0, take));
                    output.Write(buffer, 0, take);
                    sourceOffset += (ulong)take;
                    remaining -= (ulong)take;
                    done += (ulong)take;
                    var elapsed = watch.Elapsed;
                    var rate = elapsed.TotalSeconds > 0.05 ? done / elapsed.TotalSeconds : 0;
                    progress?.Report(new OperationProgress(total == 0 ? 1 : (double)done / total, done, total, rate, elapsed, ProgressMath.EstimateRemaining(done, total, elapsed), "Writing image"));
                }
            }
        }
        catch (OperationCanceledException)
        {
            log.Error("Image cancelled. The file is incomplete.");
            throw;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }

        output.Flush();
        log.Info($"Image written, {ByteSize.Format(done)} of partition data.");
        return new ImageContents(
            request.Source.SectorSize,
            request.Source.TableStyle,
            request.Source.SizeBytes,
            request.Source.Model ?? request.Source.Id,
            DateTimeOffset.UtcNow,
            request.SmartCopy,
            request.WholeDisk,
            partitions.Select(ToImagePartition).ToList(),
            extents);
    }

    public static ImageContents Read(Stream input)
    {
        if (!input.CanSeek)
            throw new DiskOperationException("The image file must be seekable.");
        input.Position = 0;
        var header = new byte[HeaderBytes];
        ReadExact(input, header);
        if (!header.AsSpan(0, 8).SequenceEqual(Magic))
            throw new DiskOperationException("This file is not a lethaldupe image.");
        var version = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
        if (version != 1)
            throw new DiskOperationException($"This image uses version {version}, which this build of lethaldupe cannot read.");
        var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(56));
        header.AsSpan(56, 4).Clear();
        var actualCrc = Crc32Util.Compute(header.AsSpan(0, 56));
        if (actualCrc != expectedCrc)
            throw new DiskOperationException("The image header is corrupt.");

        var sectorSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        var style = (PartitionTableStyle)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20));
        var diskSize = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(24));
        var created = DateTimeOffset.FromUnixTimeMilliseconds((long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(32)));
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40));
        var partitionCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(44));
        var extentCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(48));
        var nameLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(52));
        if (sectorSize is not (512 or 1024 or 2048 or 4096) || partitionCount < 0 || extentCount < 0 || nameLength is < 0 or > 240)
            throw new DiskOperationException("The image header is not usable.");
        if (partitionCount > 1024 || extentCount > NtfsSmartCopy.MaxExtents)
            throw new DiskOperationException("The image is too large to open.");

        var nameBuffer = new byte[nameLength];
        ReadExact(input, nameBuffer);
        var namePad = (4 - (nameLength & 3)) & 3;
        if (namePad > 0)
            ReadExact(input, new byte[namePad]);
        var name = Encoding.UTF8.GetString(nameBuffer);

        var partitions = new List<ImagePartition>(partitionCount);
        var record = new byte[PartitionRecordBytes];
        for (var i = 0; i < partitionCount; i++)
        {
            ReadExact(input, record);
            partitions.Add(ReadPartition(record));
        }

        var extents = new List<ImageExtent>(extentCount);
        var extentRecord = new byte[ExtentRecordBytes];
        for (var i = 0; i < extentCount; i++)
        {
            ReadExact(input, extentRecord);
            var extent = ReadExtent(extentRecord);
            if (extent.Length == 0 || extent.PayloadOffset > (ulong)input.Length || (ulong)input.Length - extent.PayloadOffset < extent.Length)
                throw new DiskOperationException("The image extent table does not match the file.");
            extents.Add(extent);
        }

        return new ImageContents(sectorSize, style, diskSize, name, created, (flags & 1) != 0, (flags & 2) != 0, partitions, extents);
    }

    public static void Restore(
        Stream input,
        IBlockDevice destination,
        RestoreRequest request,
        IOperationLog log,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var image = Read(input);
        if (image.SectorSize != request.Destination.SectorSize)
        {
            throw new SafetyException(new SafetyReport([
                new SafetyIssue(SafetyCode.SectorSizeMismatch, $"The image uses {image.SectorSize}-byte sectors and the destination uses {request.Destination.SectorSize}-byte sectors.")
            ]));
        }

        var source = DiskFromImage(image);
        var selected = image.WholeDisk
            ? new List<int>()
            : request.SelectedPartitionNumbers.Count == 0
                ? image.Partitions.Select(p => p.Number).ToList()
                : request.SelectedPartitionNumbers.ToList();
        var cloneRequest = new CloneRequest
        {
            Source = source,
            Destination = request.Destination,
            SelectedPartitionNumbers = selected,
            WholeDisk = image.WholeDisk,
            SmartCopy = false,
            Verify = false,
            ExpandLastPartition = request.ExpandLastPartition && !image.WholeDisk,
            AcknowledgeErase = request.AcknowledgeErase,
            AcknowledgeLiveSource = true,
            ConfirmationText = request.ConfirmationText,
            Mounts = request.Mounts,
            SystemDrive = request.SystemDrive,
        };
        var safety = CloneSafety.Evaluate(cloneRequest);
        if (!safety.Ok)
            throw new SafetyException(safety);

        log.Info($"Restoring {image.SourceName} ({ByteSize.Format(image.DiskSize)}) onto {request.Destination.Id}.");
        LayoutPlan? plan = null;
        if (!image.WholeDisk)
        {
            plan = LayoutPlanner.Plan(source, request.Destination.SizeBytes, request.Destination.SectorSize, cloneRequest.SelectedPartitionNumbers, request.ExpandLastPartition);
            if (!plan.Ok)
                throw new SafetyException(new SafetyReport([new SafetyIssue(SafetyCode.DestinationTooSmall, plan.Error ?? "The image does not fit.")]));
            if (plan.Warning != null)
                log.Warn(plan.Warning);
            WriteRestoreTable(destination, plan, log);
        }

        var extents = new List<CopyExtent>();
        if (image.WholeDisk)
        {
            foreach (var extent in image.Extents)
                extents.Add(new CopyExtent(extent.PayloadOffset, extent.OffsetWithinPartition, extent.Length));
        }
        else
        {
            foreach (var extent in image.Extents)
            {
                if (!selected.Contains(extent.PartitionNumber))
                    continue;
                var planned = plan!.Partitions.FirstOrDefault(p => p.SourceNumber == extent.PartitionNumber);
                if (planned == null)
                    throw new DiskOperationException($"The image refers to partition {extent.PartitionNumber}, which is not in the restore plan.");
                if (extent.OffsetWithinPartition + extent.Length > planned.SourceLength)
                    throw new DiskOperationException("An image extent runs past its partition.");
                extents.Add(new CopyExtent(extent.PayloadOffset, planned.DestOffset + extent.OffsetWithinPartition, extent.Length));
            }
        }

        var bridge = new StreamBridge(input, image.DiskSize, image.SectorSize);
        try
        {
            ExtentCopier.Copy(bridge, destination, extents, request.Verify, log, progress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            log.Error("Restore cancelled. The destination is incomplete and should be treated as erased.");
            throw;
        }

        if (plan != null)
            Grow(destination, plan, log);
        log.Info("Restore finished.");
    }

    private static void Grow(IBlockDevice destination, LayoutPlan plan, IOperationLog log)
    {
        foreach (var partition in plan.Partitions.Where(p => p.Expanded && IsNtfs(p.FileSystem)))
        {
            var boot = new byte[512];
            destination.Read(partition.DestOffset, boot);
            if (!NtfsBootSector.TryParse(boot, out var info, out _))
            {
                log.Warn("The restored NTFS partition was expanded in the partition table, but its boot sector was left unchanged.");
                continue;
            }

            var newSectors = (long)(partition.DestLength / (ulong)info.BytesPerSector);
            if (!NtfsSmartCopy.TryGetBitmapBitCount(destination, partition.DestOffset, partition.DestLength, out var bits, out _) || newSectors / info.SectorsPerCluster > bits)
            {
                log.Warn("The restored partition was expanded, but the NTFS filesystem still reports its old size.");
                continue;
            }

            destination.Write(partition.DestOffset, NtfsBootSector.WithTotalSectors(boot, newSectors));
            log.Info("Updated the restored NTFS boot sector to the expanded partition size.");
        }
    }

    private static void WriteRestoreTable(IBlockDevice destination, LayoutPlan plan, IOperationLog log)
    {
        if (plan.Geometry.Style == PartitionTableStyle.Mbr)
        {
            destination.Write(0, MbrTable.Build(plan.Geometry, plan.Partitions));
            log.Info("Wrote an MBR for the restored disk.");
            return;
        }

        var gpt = GptTable.Build(plan.Geometry, plan.Partitions);
        destination.Write(0, gpt.Primary);
        destination.Write(gpt.BackupEntriesOffset, gpt.BackupEntries);
        destination.Write(gpt.BackupHeaderOffset, gpt.BackupHeader);
        log.Info("Wrote a GPT for the restored disk.");
    }

    private static PhysicalDisk DiskFromImage(ImageContents image) => new()
    {
        Id = "image",
        DevicePath = "image",
        Model = image.SourceName,
        SizeBytes = image.DiskSize,
        SectorSize = image.SectorSize,
        Bus = "Image",
        IsRemovable = false,
        IsSystemDisk = false,
        IsBootDisk = false,
        TableStyle = image.TableStyle,
        Partitions = image.Partitions.Select(p => new DiskPartition
        {
            Number = p.Number,
            OffsetBytes = p.Offset,
            LengthBytes = p.Length,
            Label = p.Label,
            MountPoint = p.MountPoint,
            FileSystem = p.FileSystem,
            UsedBytes = p.UsedBytes,
            Kind = p.Kind,
        }).ToList(),
    };

    private static bool SourceIsLive(ImageWriteRequest request)
    {
        if (request.Source.IsSystemDisk || request.Source.IsBootDisk)
            return true;
        return request.Mounts.Any(m => string.Equals(m.DiskId, request.Source.Id, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.MountPoint))
            || request.Source.Partitions.Any(p => request.SelectedPartitionNumbers.Contains(p.Number) && !string.IsNullOrWhiteSpace(p.MountPoint));
    }

    private static bool IsNtfs(string? fileSystem) => string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);

    private static ImagePartition ToImagePartition(DiskPartition partition) => new(
        partition.Number,
        partition.Kind,
        partition.OffsetBytes,
        partition.LengthBytes,
        partition.UsedBytes,
        partition.FileSystem,
        partition.Label,
        partition.MountPoint);

    private static byte[] PartitionRecord(DiskPartition partition)
    {
        var record = new byte[PartitionRecordBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0), (uint)partition.Number);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4), (uint)partition.Kind);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(8), partition.OffsetBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(16), partition.LengthBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(24), partition.UsedBytes ?? ulong.MaxValue);
        WriteText(record.AsSpan(40, 32), partition.FileSystem);
        WriteText(record.AsSpan(72, 96), partition.Label);
        WriteText(record.AsSpan(168, 64), partition.MountPoint);
        return record;
    }

    private static ImagePartition ReadPartition(byte[] record)
    {
        var used = BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(24));
        return new ImagePartition(
            (int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(0)),
            (PartitionKind)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(4)),
            BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(8)),
            BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(16)),
            used == ulong.MaxValue ? null : used,
            ReadText(record.AsSpan(40, 32)),
            ReadText(record.AsSpan(72, 96)),
            ReadText(record.AsSpan(168, 64)));
    }

    private static byte[] ExtentRecord(ImageExtent extent)
    {
        var record = new byte[ExtentRecordBytes];
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(0), extent.PartitionNumber);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(8), extent.OffsetWithinPartition);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(16), extent.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(24), extent.PayloadOffset);
        return record;
    }

    private static ImageExtent ReadExtent(byte[] record) => new(
        BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(0)),
        BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(8)),
        BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(16)),
        BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(24)));

    private static void WriteText(Span<byte> destination, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return;
        var bytes = Encoding.UTF8.GetBytes(value);
        bytes.AsSpan(0, Math.Min(bytes.Length, destination.Length)).CopyTo(destination);
    }

    private static string? ReadText(ReadOnlySpan<byte> data)
    {
        var length = data.IndexOf((byte)0);
        if (length < 0)
            length = data.Length;
        if (length == 0)
            return null;
        return Encoding.UTF8.GetString(data[..length]);
    }

    private static void ReadExact(Stream stream, byte[] buffer)
    {
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = stream.Read(buffer, filled, buffer.Length - filled);
            if (read == 0)
                throw new DiskOperationException("The image file ended early.");
            filled += read;
        }
    }

    private sealed class StreamBridge : IBlockDevice
    {
        private readonly Stream _stream;
        public StreamBridge(Stream stream, ulong size, int sectorSize)
        {
            _stream = stream;
            SizeBytes = size;
            SectorSize = sectorSize;
        }

        public string Name => "image";
        public ulong SizeBytes { get; }
        public int SectorSize { get; }

        public void Read(ulong offset, Span<byte> buffer)
        {
            _stream.Position = (long)offset;
            var temp = buffer.ToArray();
            var filled = 0;
            while (filled < temp.Length)
            {
                var read = _stream.Read(temp, filled, temp.Length - filled);
                if (read == 0)
                    throw new DiskOperationException("The image ended before the extent was restored.");
                filled += read;
            }

            temp.CopyTo(buffer);
        }

        public void Write(ulong offset, ReadOnlySpan<byte> buffer) =>
            throw new DiskOperationException("An image cannot be written through the restore reader.");

        public void Flush() { }
        public void Dispose() { }
    }
}
