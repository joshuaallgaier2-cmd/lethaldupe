namespace LethalDupe.Core;

public static class ExtentCopier
{
    public const int ChunkBytes = 1024 * 1024;

    public static void Copy(
        IBlockDevice source,
        IBlockDevice destination,
        IReadOnlyList<CopyExtent> extents,
        bool verify,
        IOperationLog log,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        ulong total = 0;
        foreach (var extent in extents)
            total += extent.Length;
        if (verify)
            total += total;

        var copied = 0UL;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ChunkBytes);
        var verifyBuffer = verify ? System.Buffers.ArrayPool<byte>.Shared.Rent(ChunkBytes) : null;
        try
        {
            Report(progress, copied, total, watch, "Copying data");
            foreach (var extent in extents)
            {
                var done = 0UL;
                while (done < extent.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var take = (int)Math.Min((ulong)ChunkBytes, extent.Length - done);
                    var span = buffer.AsSpan(0, take);
                    source.Read(extent.SourceOffset + done, span);
                    destination.Write(extent.DestinationOffset + done, span);
                    done += (ulong)take;
                    copied += (ulong)take;
                    Report(progress, copied, total, watch, "Copying data");
                }
            }

            if (verify && verifyBuffer != null)
                Verify(source, destination, extents, buffer, verifyBuffer, ref copied, total, watch, log, progress, cancellationToken);

            destination.Flush();
            Report(progress, total, total, watch, "Finished");
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            if (verifyBuffer != null)
                System.Buffers.ArrayPool<byte>.Shared.Return(verifyBuffer);
        }
    }

    public static void Verify(
        IBlockDevice source,
        IBlockDevice destination,
        IReadOnlyList<CopyExtent> extents,
        IOperationLog log,
        CancellationToken cancellationToken)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ChunkBytes);
        var verifyBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            ulong copied = 0;
            ulong total = 0;
            foreach (var extent in extents)
                total += extent.Length;
            Verify(source, destination, extents, buffer, verifyBuffer, ref copied, total, System.Diagnostics.Stopwatch.StartNew(), log, null, cancellationToken);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            System.Buffers.ArrayPool<byte>.Shared.Return(verifyBuffer);
        }
    }

    private static void Verify(
        IBlockDevice source,
        IBlockDevice destination,
        IReadOnlyList<CopyExtent> extents,
        byte[] buffer,
        byte[] verifyBuffer,
        ref ulong copied,
        ulong total,
        System.Diagnostics.Stopwatch watch,
        IOperationLog log,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        log.Info("Verifying the destination against the source.");
        Report(progress, copied, total, watch, "Verifying");
        foreach (var extent in extents)
        {
            var done = 0UL;
            while (done < extent.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var take = (int)Math.Min((ulong)ChunkBytes, extent.Length - done);
                var left = buffer.AsSpan(0, take);
                var right = verifyBuffer.AsSpan(0, take);
                source.Read(extent.SourceOffset + done, left);
                destination.Read(extent.DestinationOffset + done, right);
                if (!left.SequenceEqual(right))
                {
                    var at = FirstDifference(left, right);
                    throw new DiskOperationException(
                        $"Verify failed at destination offset {ByteSize.Format(extent.DestinationOffset + done + (ulong)at)}.");
                }

                done += (ulong)take;
                copied += (ulong)take;
                Report(progress, copied, total, watch, "Verifying");
            }
        }
    }

    private static int FirstDifference(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        var length = Math.Min(left.Length, right.Length);
        for (var i = 0; i < length; i++)
        {
            if (left[i] != right[i])
                return i;
        }

        return 0;
    }

    private static void Report(IProgress<OperationProgress>? progress, ulong done, ulong total, System.Diagnostics.Stopwatch watch, string stage)
    {
        var elapsed = watch.Elapsed;
        var rate = elapsed.TotalSeconds > 0.05 ? done / elapsed.TotalSeconds : 0;
        var fraction = total == 0 ? 1 : Math.Clamp((double)done / total, 0, 1);
        progress?.Report(new OperationProgress(fraction, done, total, rate, elapsed, ProgressMath.EstimateRemaining(done, total, elapsed), stage));
    }
}

public static class CloneWorkflow
{
    public static void Execute(
        CloneRequest request,
        IBlockDevice source,
        IBlockDevice destination,
        IOperationLog log,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        var safety = CloneSafety.Evaluate(request);
        if (!safety.Ok)
            throw new SafetyException(safety);

        log.Info($"Cloning {request.Source.Id} ({request.Source.Model}) to {request.Destination.Id} ({request.Destination.Model}).");
        if (request.Destination.SizeBytes != destination.SizeBytes)
            DiskIdentity.EnsureReportedSize(request.Destination.SizeBytes, destination.SizeBytes, destination.Name);

        List<CopyExtent> extents;
        LayoutPlan? plan = null;
        if (request.WholeDisk)
        {
            log.Info("Whole-disk sector copy.");
            extents = [new CopyExtent(0, 0, request.Source.SizeBytes)];
        }
        else
        {
            plan = LayoutPlanner.Plan(
                request.Source,
                request.Destination.SizeBytes,
                request.Destination.SectorSize,
                request.SelectedPartitionNumbers,
                request.ExpandLastPartition);
            if (!plan.Ok)
                throw new SafetyException(new SafetyReport([new SafetyIssue(SafetyCode.DestinationTooSmall, plan.Error ?? "The layout does not fit.")]));
            if (plan.Warning != null)
                log.Warn(plan.Warning);
            extents = BuildPartitionExtents(request, plan, source, log);
        }

        Validate(extents, source.SizeBytes, destination.SizeBytes, request.Destination.SectorSize);
        var bytes = extents.Aggregate(0UL, (sum, extent) => sum + extent.Length);
        log.Info($"Copying {ByteSize.Format(bytes)} in {extents.Count} extent(s). Free space inside a smart-copied NTFS partition is not copied.");

        if (plan != null)
            WriteTable(destination, plan, log);

        try
        {
            ExtentCopier.Copy(source, destination, extents, request.Verify, log, progress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            log.Error("Cancelled. The destination is incomplete and should be treated as erased.");
            throw;
        }

        if (plan != null)
            TryGrowFilesystems(destination, plan, log);

        log.Info("Clone finished.");
    }

    private static List<CopyExtent> BuildPartitionExtents(CloneRequest request, LayoutPlan plan, IBlockDevice source, IOperationLog log)
    {
        var extents = new List<CopyExtent>();
        foreach (var partition in plan.Partitions)
        {
            var name = partition.Label ?? partition.FileSystem ?? $"Partition {partition.SourceNumber}";
            var smart = request.SmartCopy && IsNtfs(partition.FileSystem);
            string? reason = null;
            List<CopyExtent>? smartExtents = null;
            if (smart && NtfsSmartCopy.TryBuildExtents(source, partition.SourceOffset, partition.SourceLength, partition.DestOffset, out smartExtents, out reason))
            {
                var smartBytes = smartExtents.Aggregate(0UL, (sum, extent) => sum + extent.Length);
                log.Info($"Smart copy {name}: {ByteSize.Format(smartBytes)} used of {ByteSize.Format(partition.SourceLength)}.");
                extents.AddRange(smartExtents!);
                continue;
            }

            if (smart)
                log.Warn($"Smart copy is not available for {name} ({reason}). Copying it sector by sector.");
            else if (request.SmartCopy)
                log.Info($"{name} is not NTFS. Copying it sector by sector.");

            extents.Add(new CopyExtent(partition.SourceOffset, partition.DestOffset, partition.SourceLength));
        }

        return extents;
    }

    private static void WriteTable(IBlockDevice destination, LayoutPlan plan, IOperationLog log)
    {
        if (plan.Geometry.Style == PartitionTableStyle.Mbr)
        {
            destination.Write(0, MbrTable.Build(plan.Geometry, plan.Partitions));
            log.Info("Wrote a new MBR partition table.");
            return;
        }

        var gpt = GptTable.Build(plan.Geometry, plan.Partitions);
        destination.Write(0, gpt.Primary);
        destination.Write(gpt.BackupEntriesOffset, gpt.BackupEntries);
        destination.Write(gpt.BackupHeaderOffset, gpt.BackupHeader);
        log.Info("Wrote a new GPT, including the backup table at the end of the destination.");
    }

    private static void TryGrowFilesystems(IBlockDevice destination, LayoutPlan plan, IOperationLog log)
    {
        foreach (var partition in plan.Partitions)
        {
            if (!partition.Expanded)
                continue;
            var name = partition.Label ?? $"Partition {partition.SourceNumber}";
            if (!IsNtfs(partition.FileSystem))
            {
                log.Warn($"{name} was expanded in the partition table. Its filesystem was not resized.");
                continue;
            }

            var boot = new byte[512];
            destination.Read(partition.DestOffset, boot);
            if (!NtfsBootSector.TryParse(boot, out var info, out var error))
            {
                log.Warn($"{name} was expanded, but the NTFS boot sector could not be updated ({error}).");
                continue;
            }

            var newSectors = (long)(partition.DestLength / (ulong)info.BytesPerSector);
            var newClusters = newSectors / info.SectorsPerCluster;
            if (!NtfsSmartCopy.TryGetBitmapBitCount(destination, partition.DestOffset, partition.DestLength, out var bits, out var why) || newClusters > bits)
            {
                log.Warn($"{name} was expanded to {ByteSize.Format(partition.DestLength)}, but the NTFS bitmap does not cover the new size{(why == null ? "" : $" ({why})")}. The filesystem still reports its old size. Grow it with the operating system's disk tools.");
                continue;
            }

            destination.Write(partition.DestOffset, NtfsBootSector.WithTotalSectors(boot, newSectors));
            log.Info($"Updated the NTFS boot sector on {name} to {ByteSize.Format(partition.DestLength)}.");
        }
    }

    private static void Validate(IReadOnlyList<CopyExtent> extents, ulong sourceSize, ulong destinationSize, int sectorSize)
    {
        if (sectorSize <= 0)
            throw new DiskOperationException("The destination sector size is unknown.");
        foreach (var extent in extents)
        {
            if (extent.Length == 0)
                throw new DiskOperationException("Refusing to copy an empty extent.");
            if (extent.SourceOffset % (ulong)sectorSize != 0
                || extent.DestinationOffset % (ulong)sectorSize != 0
                || extent.Length % (ulong)sectorSize != 0)
            {
                throw new DiskOperationException("A copy extent is not aligned to the sector size.");
            }

            if (extent.SourceOffset > sourceSize || sourceSize - extent.SourceOffset < extent.Length)
                throw new DiskOperationException("A copy extent runs past the end of the source disk.");
            if (extent.DestinationOffset > destinationSize || destinationSize - extent.DestinationOffset < extent.Length)
                throw new DiskOperationException("A copy extent runs past the end of the destination disk.");
        }
    }

    private static bool IsNtfs(string? fileSystem) =>
        string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);
}
