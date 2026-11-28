using System.Buffers.Binary;

namespace LethalDupe.Core;

public readonly record struct NtfsBootInfo(
    int BytesPerSector,
    int SectorsPerCluster,
    int ClusterSize,
    long TotalSectors,
    long MftCluster,
    int BytesPerMftRecord);

public static class NtfsBootSector
{
    public static bool TryParse(ReadOnlySpan<byte> sector, out NtfsBootInfo info, out string? error)
    {
        info = default;
        error = null;
        if (sector.Length < 512)
        {
            error = "The boot sector is shorter than 512 bytes.";
            return false;
        }

        if (sector[3] != (byte)'N' || sector[4] != (byte)'T' || sector[5] != (byte)'F' || sector[6] != (byte)'S')
        {
            error = "The partition does not start with an NTFS boot sector.";
            return false;
        }

        if (sector[510] != 0x55 || sector[511] != 0xAA)
        {
            error = "The NTFS boot sector signature is missing.";
            return false;
        }

        var bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(sector.Slice(0x0B, 2));
        var sectorsPerCluster = sector[0x0D];
        if (bytesPerSector is not (512 or 1024 or 2048 or 4096) || sectorsPerCluster == 0 || (sectorsPerCluster & (sectorsPerCluster - 1)) != 0)
        {
            error = "The NTFS cluster size is not usable.";
            return false;
        }

        var totalSectors = BinaryPrimitives.ReadInt64LittleEndian(sector.Slice(0x28, 8));
        var mftCluster = BinaryPrimitives.ReadInt64LittleEndian(sector.Slice(0x30, 8));
        var clustersPerRecord = (sbyte)sector[0x40];
        var bytesPerRecord = clustersPerRecord < 0
            ? 1 << -clustersPerRecord
            : clustersPerRecord * bytesPerSector * sectorsPerCluster;
        if (bytesPerRecord is < 512 or > 4096 || totalSectors <= 0 || mftCluster < 0)
        {
            error = "The NTFS boot sector geometry is not usable.";
            return false;
        }

        info = new NtfsBootInfo(bytesPerSector, sectorsPerCluster, bytesPerSector * sectorsPerCluster, totalSectors, mftCluster, bytesPerRecord);
        return true;
    }

    public static byte[] WithTotalSectors(ReadOnlySpan<byte> sector, long totalSectors)
    {
        var copy = sector[..512].ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(0x28), totalSectors);
        return copy;
    }

    public static byte[] Create(int bytesPerSector, int sectorsPerCluster, long totalSectors, long mftCluster, int bytesPerMftRecord)
    {
        var sector = new byte[bytesPerSector];
        sector[0] = 0xEB;
        sector[1] = 0x52;
        sector[2] = 0x90;
        "NTFS    "u8.CopyTo(sector.AsSpan(3));
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x0B), (ushort)bytesPerSector);
        sector[0x0D] = (byte)sectorsPerCluster;
        sector[0x15] = 0xF8;
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x18), 63);
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0x1A), 255);
        BinaryPrimitives.WriteInt64LittleEndian(sector.AsSpan(0x28), totalSectors);
        BinaryPrimitives.WriteInt64LittleEndian(sector.AsSpan(0x30), mftCluster);
        BinaryPrimitives.WriteInt64LittleEndian(sector.AsSpan(0x38), mftCluster);
        var shift = System.Numerics.BitOperations.TrailingZeroCount(bytesPerMftRecord);
        sector[0x40] = (byte)(sbyte)-shift;
        sector[0x44] = 1;
        sector[510] = 0x55;
        sector[511] = 0xAA;
        return sector;
    }
}

public readonly record struct DataRun(long FirstCluster, long ClusterCount, bool Sparse);

public static class NtfsRuns
{
    public static bool TryParse(ReadOnlySpan<byte> data, out List<DataRun> runs, out string? error)
    {
        runs = [];
        error = null;
        long lcn = 0;
        var index = 0;
        while (index < data.Length)
        {
            var header = data[index++];
            if (header == 0)
                return true;
            var lengthBytes = header & 0x0F;
            var offsetBytes = (header >> 4) & 0x0F;
            if (lengthBytes is 0 or > 8 || offsetBytes > 8 || index + lengthBytes + offsetBytes > data.Length)
            {
                error = "The NTFS data run is truncated or malformed.";
                return false;
            }

            var length = ReadUnsigned(data.Slice(index, lengthBytes));
            index += lengthBytes;
            if (offsetBytes == 0)
            {
                runs.Add(new DataRun(-1, (long)length, true));
                continue;
            }

            var delta = ReadSigned(data.Slice(index, offsetBytes));
            index += offsetBytes;
            lcn += delta;
            if (lcn < 0)
            {
                error = "An NTFS data run landed before the start of the volume.";
                return false;
            }

            runs.Add(new DataRun(lcn, (long)length, false));
        }

        return true;
    }

    public static byte[] Encode(IReadOnlyList<(long Cluster, long Count)> absoluteRuns)
    {
        var buffer = new List<byte>();
        long previous = 0;
        foreach (var (cluster, count) in absoluteRuns)
        {
            var delta = cluster - previous;
            previous = cluster;
            var lengthSize = UnsignedSize((ulong)count);
            var offsetSize = SignedSize(delta);
            buffer.Add((byte)(lengthSize | (offsetSize << 4)));
            WriteUnsigned(buffer, (ulong)count, lengthSize);
            WriteSigned(buffer, delta, offsetSize);
        }

        buffer.Add(0);
        return buffer.ToArray();
    }

    private static int UnsignedSize(ulong value)
    {
        var size = 1;
        while (value > 0xFF && size < 8)
        {
            value >>= 8;
            size++;
        }

        return size;
    }

    private static int SignedSize(long value)
    {
        for (var size = 1; size <= 8; size++)
        {
            var min = -(1L << (size * 8 - 1));
            var max = (1L << (size * 8 - 1)) - 1;
            if (value >= min && value <= max)
                return size;
        }

        return 8;
    }

    private static ulong ReadUnsigned(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        for (var i = 0; i < bytes.Length; i++)
            value |= (ulong)bytes[i] << (8 * i);
        return value;
    }

    private static long ReadSigned(ReadOnlySpan<byte> bytes)
    {
        ulong value = ReadUnsigned(bytes);
        var bits = bytes.Length * 8;
        if (bits >= 64)
            return (long)value;
        var sign = 1UL << (bits - 1);
        if ((value & sign) != 0)
            value |= ulong.MaxValue << bits;
        return (long)value;
    }

    private static void WriteUnsigned(List<byte> buffer, ulong value, int size)
    {
        for (var i = 0; i < size; i++)
            buffer.Add((byte)(value >> (8 * i)));
    }

    private static void WriteSigned(List<byte> buffer, long value, int size) =>
        WriteUnsigned(buffer, (ulong)value, size);
}

public static class NtfsRecords
{
    public static bool TryApplyFixup(Span<byte> record, out string? error)
    {
        error = null;
        if (record.Length < 32 || record[0] != (byte)'F' || record[1] != (byte)'I' || record[2] != (byte)'L' || record[3] != (byte)'E')
        {
            error = "The MFT record is not a FILE record.";
            return false;
        }

        var usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(4, 2));
        var usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(6, 2));
        if (usaCount <= 1)
            return true;
        var sectors = usaCount - 1;
        if (usaOffset + usaCount * 2 > record.Length || record.Length % sectors != 0)
        {
            error = "The MFT update sequence is invalid.";
            return false;
        }

        var sectorSize = record.Length / sectors;
        var usn = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(usaOffset, 2));
        for (var sector = 0; sector < sectors; sector++)
        {
            var tail = (sector + 1) * sectorSize - 2;
            var found = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(tail, 2));
            if (found != usn)
            {
                error = "The MFT fixup sequence does not match.";
                return false;
            }

            var original = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(usaOffset + 2 + sector * 2, 2));
            BinaryPrimitives.WriteUInt16LittleEndian(record.Slice(tail, 2), original);
        }

        return true;
    }

    public static void WriteFixup(Span<byte> record)
    {
        const ushort usaOffset = 0x30;
        var usaCount = (ushort)(1 + record.Length / 512);
        BinaryPrimitives.WriteUInt16LittleEndian(record.Slice(4), usaOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(record.Slice(6), usaCount);
        const ushort usn = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(record.Slice(usaOffset), usn);
        for (var sector = 0; sector < usaCount - 1; sector++)
        {
            var tail = (sector + 1) * 512 - 2;
            var original = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(tail, 2));
            BinaryPrimitives.WriteUInt16LittleEndian(record.Slice(usaOffset + 2 + sector * 2, 2), original);
            BinaryPrimitives.WriteUInt16LittleEndian(record.Slice(tail, 2), usn);
        }
    }

    public static bool TryFindUnnamedData(
        ReadOnlySpan<byte> record,
        out List<DataRun> runs,
        out ulong dataSize,
        out bool resident,
        out byte[]? residentData,
        out string? error)
    {
        runs = [];
        dataSize = 0;
        resident = false;
        residentData = null;
        error = null;
        if (record.Length < 0x16)
        {
            error = "The MFT record is too short.";
            return false;
        }

        var offset = (int)BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(0x14, 2));
        while (offset + 8 <= record.Length)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(offset, 4));
            if (type == 0xFFFFFFFF)
                break;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(offset + 4, 4));
            if (length < 16 || offset + length > record.Length)
            {
                error = "An MFT attribute is truncated.";
                return false;
            }

            var nameLength = record[offset + 9];
            var nonResident = record[offset + 8];
            if (type == 0x80 && nameLength == 0)
            {
                if (nonResident == 0)
                {
                    var valueLength = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(offset + 0x10, 4));
                    var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(offset + 0x14, 2));
                    if (valueOffset + valueLength > length)
                    {
                        error = "The resident $DATA attribute is truncated.";
                        return false;
                    }

                    resident = true;
                    dataSize = valueLength;
                    residentData = record.Slice(offset + valueOffset, (int)valueLength).ToArray();
                    return true;
                }

                var runOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(offset + 0x20, 2));
                if (runOffset >= length)
                {
                    error = "The $DATA run list is missing.";
                    return false;
                }

                dataSize = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(offset + 0x30, 8));
                if (!NtfsRuns.TryParse(record.Slice(offset + runOffset, (int)length - runOffset), out runs, out error))
                    return false;
                return true;
            }

            offset += (int)length;
        }

        error = "The MFT record has no unnamed $DATA attribute.";
        return false;
    }

    public static byte[] CreateDataRecord(int recordSize, int index, byte[] runs, ulong dataSize, ulong allocatedSize, long highestVcn)
    {
        var record = new byte[recordSize];
        record[0] = (byte)'F';
        record[1] = (byte)'I';
        record[2] = (byte)'L';
        record[3] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x10), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x14), 0x38);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x16), 0x01);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0x1C), (uint)recordSize);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0x2C), (uint)index);

        const int attribute = 0x38;
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(attribute), 0x80);
        record[attribute + 8] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(attribute + 0x18), (ulong)Math.Max(0, highestVcn));
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(attribute + 0x20), 0x40);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(attribute + 0x28), allocatedSize);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(attribute + 0x30), dataSize);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(attribute + 0x38), dataSize);
        runs.CopyTo(record.AsSpan(attribute + 0x40));
        var attributeLength = (0x40 + runs.Length + 7) & ~7;
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(attribute + 4), (uint)attributeLength);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(attribute + attributeLength), 0xFFFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0x18), (uint)(attribute + attributeLength + 4));
        WriteFixup(record);
        return record;
    }
}

public readonly record struct CopyExtent(ulong SourceOffset, ulong DestinationOffset, ulong Length);

public static class NtfsSmartCopy
{
    public const int MaxExtents = 250_000;

    public static bool TryBuildExtents(
        IBlockDevice source,
        ulong partitionOffset,
        ulong partitionLength,
        ulong destinationOffset,
        out List<CopyExtent> extents,
        out string? reason)
    {
        extents = [];
        reason = null;
        if (!TryReadBitmap(source, partitionOffset, partitionLength, out var info, out var bitmap, out reason))
            return false;

        var clusters = (long)(partitionLength / (ulong)info.ClusterSize);
        var limit = Math.Min(clusters, bitmap.Length * 8L);
        ulong runStart = 0;
        var inRun = false;
        for (long cluster = 0; cluster < limit; cluster++)
        {
            var used = (bitmap[cluster >> 3] & (1 << (int)(cluster & 7))) != 0;
            if (used)
            {
                if (!inRun)
                {
                    runStart = (ulong)cluster;
                    inRun = true;
                }
            }
            else if (inRun)
            {
                Add(extents, partitionOffset, destinationOffset, (ulong)info.ClusterSize, runStart, (ulong)cluster - runStart);
                inRun = false;
                if (extents.Count > MaxExtents)
                {
                    reason = "The volume is too fragmented for smart copy.";
                    extents.Clear();
                    return false;
                }
            }
        }

        if (inRun)
            Add(extents, partitionOffset, destinationOffset, (ulong)info.ClusterSize, runStart, (ulong)limit - runStart);

        if (extents.Count == 0 || extents[0].SourceOffset != partitionOffset)
        {
            extents.Insert(0, new CopyExtent(partitionOffset, destinationOffset, (ulong)info.ClusterSize));
            Coalesce(extents);
        }

        if (extents.Count == 0)
        {
            reason = "The NTFS bitmap did not describe any clusters.";
            return false;
        }

        return true;
    }

    public static bool TryGetBitmapBitCount(IBlockDevice source, ulong partitionOffset, ulong partitionLength, out long bits, out string? reason)
    {
        bits = 0;
        if (!TryReadBitmap(source, partitionOffset, partitionLength, out _, out var bitmap, out reason))
            return false;
        bits = bitmap.Length * 8L;
        return true;
    }

    private static bool TryReadBitmap(
        IBlockDevice source,
        ulong partitionOffset,
        ulong partitionLength,
        out NtfsBootInfo info,
        out byte[] bitmap,
        out string? reason)
    {
        info = default;
        bitmap = [];
        reason = null;
        var boot = new byte[512];
        try
        {
            source.Read(partitionOffset, boot);
        }
        catch (Exception ex)
        {
            reason = "Could not read the NTFS boot sector: " + ex.Message;
            return false;
        }

        if (!NtfsBootSector.TryParse(boot, out info, out reason))
            return false;
        if ((ulong)info.MftCluster * (ulong)info.ClusterSize >= partitionLength)
        {
            reason = "The NTFS MFT sits outside the partition.";
            return false;
        }

        var record0 = new byte[info.BytesPerMftRecord];
        try
        {
            source.Read(partitionOffset + (ulong)info.MftCluster * (ulong)info.ClusterSize, record0);
        }
        catch (Exception ex)
        {
            reason = "Could not read the MFT: " + ex.Message;
            return false;
        }

        if (!NtfsRecords.TryApplyFixup(record0, out reason))
            return false;
        if (!NtfsRecords.TryFindUnnamedData(record0, out var mftRuns, out _, out var resident, out _, out reason) || resident)
        {
            reason ??= "The MFT $DATA attribute is not usable.";
            return false;
        }

        var record6Offset = 6UL * (ulong)info.BytesPerMftRecord;
        if (!TryReadFile(source, partitionOffset, info.ClusterSize, mftRuns, record6Offset, info.BytesPerMftRecord, out var record6, out reason))
        {
            reason = "Could not read the $Bitmap file record. " + reason;
            return false;
        }

        if (!NtfsRecords.TryApplyFixup(record6, out reason))
            return false;
        if (!NtfsRecords.TryFindUnnamedData(record6, out var bitmapRuns, out var dataSize, out var bitmapResident, out var residentBytes, out reason))
            return false;
        if (bitmapResident)
        {
            bitmap = residentBytes ?? [];
            return true;
        }

        if (dataSize == 0 || dataSize > 64 * 1024 * 1024)
        {
            reason = "The NTFS bitmap size is not usable.";
            return false;
        }

        if (!TryReadFile(source, partitionOffset, info.ClusterSize, bitmapRuns, 0, (int)dataSize, out bitmap, out reason))
        {
            reason = "Could not read the NTFS allocation bitmap. " + reason;
            return false;
        }

        return true;
    }

    private static bool TryReadFile(
        IBlockDevice source,
        ulong partitionOffset,
        int clusterSize,
        IReadOnlyList<DataRun> runs,
        ulong fileOffset,
        int length,
        out byte[] data,
        out string? error)
    {
        data = new byte[length];
        error = null;
        var filled = 0;
        while (filled < length)
        {
            if (!TryMap(runs, clusterSize, fileOffset + (ulong)filled, out var sparse, out var diskCluster, out var offsetInCluster, out var available, out error))
                return false;
            var take = (int)Math.Min((ulong)(length - filled), available);
            if (sparse)
            {
                data.AsSpan(filled, take).Clear();
            }
            else
            {
                try
                {
                    source.Read(partitionOffset + diskCluster * (ulong)clusterSize + offsetInCluster, data.AsSpan(filled, take));
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }

            filled += take;
        }

        return true;
    }

    private static bool TryMap(
        IReadOnlyList<DataRun> runs,
        int clusterSize,
        ulong fileOffset,
        out bool sparse,
        out ulong diskCluster,
        out ulong offsetInCluster,
        out ulong available,
        out string? error)
    {
        sparse = false;
        diskCluster = 0;
        offsetInCluster = 0;
        available = 0;
        error = null;
        var remaining = fileOffset;
        foreach (var run in runs)
        {
            var runBytes = (ulong)run.ClusterCount * (ulong)clusterSize;
            if (remaining >= runBytes)
            {
                remaining -= runBytes;
                continue;
            }

            available = runBytes - remaining;
            if (run.Sparse)
            {
                sparse = true;
                return true;
            }

            diskCluster = (ulong)run.FirstCluster + remaining / (ulong)clusterSize;
            offsetInCluster = remaining % (ulong)clusterSize;
            return true;
        }

        error = "The file offset is past the end of the NTFS run list.";
        return false;
    }

    private static void Add(List<CopyExtent> extents, ulong partitionOffset, ulong destinationOffset, ulong clusterSize, ulong startCluster, ulong count)
    {
        extents.Add(new CopyExtent(
            partitionOffset + startCluster * clusterSize,
            destinationOffset + startCluster * clusterSize,
            count * clusterSize));
    }

    private static void Coalesce(List<CopyExtent> extents)
    {
        if (extents.Count < 2)
            return;
        extents.Sort((a, b) => a.SourceOffset.CompareTo(b.SourceOffset));
        var merged = new List<CopyExtent> { extents[0] };
        for (var i = 1; i < extents.Count; i++)
        {
            var previous = merged[^1];
            var current = extents[i];
            if (previous.SourceOffset + previous.Length == current.SourceOffset
                && previous.DestinationOffset + previous.Length == current.DestinationOffset)
            {
                merged[^1] = previous with { Length = previous.Length + current.Length };
            }
            else
            {
                merged.Add(current);
            }
        }

        extents.Clear();
        extents.AddRange(merged);
    }
}

public static class SyntheticNtfs
{
    public sealed record Volume(
        int ClusterSize,
        long TotalClusters,
        long BitmapCluster,
        int BitmapClusters,
        IReadOnlyList<long> UsedClusters);

    public static Volume Write(
        IBlockDevice device,
        ulong partitionOffset,
        ulong partitionLength,
        IReadOnlyList<long> extraUsedClusters,
        byte marker = 0x5A)
    {
        const int bytesPerSector = 512;
        const int sectorsPerCluster = 8;
        const int clusterSize = 4096;
        const int recordSize = 1024;
        var totalSectors = (long)(partitionLength / bytesPerSector);
        var totalClusters = (long)(partitionLength / clusterSize);
        const long mftCluster = 4;
        const int mftClusters = 4;
        var bitmapBytes = (totalClusters + 7) / 8;
        var bitmapClusters = (int)((bitmapBytes + clusterSize - 1) / clusterSize);
        const long bitmapCluster = 64;
        if (bitmapCluster + bitmapClusters >= totalClusters || mftCluster + mftClusters >= bitmapCluster)
            throw new DiskOperationException("The partition is too small for a synthetic NTFS volume.");

        var boot = NtfsBootSector.Create(bytesPerSector, sectorsPerCluster, totalSectors, mftCluster, recordSize);
        device.Write(partitionOffset, boot);

        var used = new SortedSet<long> { 0, 1, 2, 3 };
        for (var cluster = mftCluster; cluster < mftCluster + mftClusters; cluster++)
            used.Add(cluster);
        for (var cluster = bitmapCluster; cluster < bitmapCluster + bitmapClusters; cluster++)
            used.Add(cluster);
        foreach (var cluster in extraUsedClusters)
        {
            if (cluster > bitmapCluster + bitmapClusters && cluster < totalClusters)
                used.Add(cluster);
        }

        var bitmap = new byte[bitmapClusters * clusterSize];
        foreach (var cluster in used)
            bitmap[cluster >> 3] |= (byte)(1 << (int)(cluster & 7));
        device.Write(partitionOffset + (ulong)bitmapCluster * clusterSize, bitmap);

        var mftRuns = NtfsRuns.Encode([(mftCluster, mftClusters)]);
        var bitmapRuns = NtfsRuns.Encode([(bitmapCluster, bitmapClusters)]);
        var mft = new byte[mftClusters * clusterSize];
        var record0 = NtfsRecords.CreateDataRecord(recordSize, 0, mftRuns, (ulong)mft.Length, (ulong)mft.Length, mftClusters - 1);
        var record6 = NtfsRecords.CreateDataRecord(recordSize, 6, bitmapRuns, (ulong)bitmapBytes, (ulong)bitmap.Length, bitmapClusters - 1);
        record0.CopyTo(mft.AsSpan(0));
        record6.CopyTo(mft.AsSpan(6 * recordSize));
        device.Write(partitionOffset + (ulong)mftCluster * clusterSize, mft);

        var mark = new byte[clusterSize];
        Array.Fill(mark, marker);
        foreach (var cluster in extraUsedClusters)
        {
            if (used.Contains(cluster) && cluster >= bitmapCluster + bitmapClusters)
                device.Write(partitionOffset + (ulong)cluster * clusterSize, mark);
        }

        return new Volume(clusterSize, totalClusters, bitmapCluster, bitmapClusters, used.ToList());
    }
}
