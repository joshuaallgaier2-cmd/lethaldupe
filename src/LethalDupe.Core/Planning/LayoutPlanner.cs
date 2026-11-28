namespace LethalDupe.Core;

public readonly record struct DiskGeometry(
    ulong DiskSize,
    int SectorSize,
    PartitionTableStyle Style,
    ulong FirstUsableByte,
    ulong LastUsableExclusive,
    int EntrySectors)
{
    public const ulong Alignment = 1024 * 1024;
    public const ulong MbrLimit = 2UL << 40;

    public static DiskGeometry Create(ulong diskSize, int sectorSize, PartitionTableStyle style)
    {
        if (sectorSize is not (512 or 1024 or 2048 or 4096))
            throw new DiskOperationException($"Unsupported sector size {sectorSize}.");
        if (diskSize < (ulong)sectorSize * 64)
            throw new DiskOperationException("The disk is too small to hold a partition table.");

        var usableStyle = style == PartitionTableStyle.Mbr ? PartitionTableStyle.Mbr : PartitionTableStyle.Gpt;
        var sectors = diskSize / (ulong)sectorSize;
        if (usableStyle == PartitionTableStyle.Mbr)
        {
            var end = diskSize - (diskSize % (ulong)sectorSize);
            if (end > MbrLimit)
                end = MbrLimit;
            var first = Math.Min(Alignment, end);
            return new DiskGeometry(diskSize, sectorSize, usableStyle, first, end, 0);
        }

        var entrySectors = (GptTable.EntryBytes + sectorSize - 1) / sectorSize;
        var firstRaw = (ulong)(2 + entrySectors) * (ulong)sectorSize;
        var firstAligned = AlignUp(firstRaw, Alignment);
        var backupEntriesLba = sectors - 1 - (ulong)entrySectors;
        var lastExclusive = backupEntriesLba * (ulong)sectorSize;
        if (lastExclusive <= firstAligned)
            throw new DiskOperationException("The disk is too small for a GPT layout.");
        return new DiskGeometry(diskSize, sectorSize, PartitionTableStyle.Gpt, firstAligned, lastExclusive, entrySectors);
    }

    public static ulong AlignUp(ulong value, ulong alignment)
    {
        if (alignment == 0)
            return value;
        var remainder = value % alignment;
        return remainder == 0 ? value : value + (alignment - remainder);
    }

    public static ulong AlignDown(ulong value, ulong alignment)
    {
        if (alignment == 0)
            return value;
        return value - (value % alignment);
    }
}

public sealed record PlannedPartition(
    int SourceNumber,
    ulong SourceOffset,
    ulong DestOffset,
    ulong SourceLength,
    ulong DestLength,
    bool Expanded,
    PartitionKind Kind,
    string? Label,
    string? FileSystem,
    string? MountPoint,
    bool IsBoot);

public sealed record LayoutPlan(
    bool Ok,
    string? Error,
    string? Warning,
    DiskGeometry Geometry,
    IReadOnlyList<PlannedPartition> Partitions)
{
    public static LayoutPlan Fail(string error) =>
        new(false, error, null, default, []);
}

public static class LayoutPlanner
{
    public static LayoutPlan Plan(
        PhysicalDisk source,
        ulong destinationSize,
        int destinationSectorSize,
        IReadOnlyList<int> selectedNumbers,
        bool expandLast)
    {
        DiskGeometry geometry;
        try
        {
            geometry = DiskGeometry.Create(destinationSize, destinationSectorSize, source.TableStyle);
        }
        catch (DiskOperationException ex)
        {
            return LayoutPlan.Fail(ex.Message);
        }

        var wanted = selectedNumbers.Distinct().ToHashSet();
        var selected = source.Partitions
            .Where(p => wanted.Contains(p.Number))
            .OrderBy(p => p.OffsetBytes)
            .ToList();
        if (selected.Count != wanted.Count)
            return LayoutPlan.Fail("A selected partition is not on the source disk.");
        if (selected.Count == 0)
            return LayoutPlan.Fail("Select at least one partition.");

        for (var i = 1; i < selected.Count; i++)
        {
            var previous = selected[i - 1];
            if (previous.OffsetBytes + previous.LengthBytes > selected[i].OffsetBytes)
                return LayoutPlan.Fail("The source partitions overlap, so lethaldupe will not clone them.");
        }

        if (geometry.Style == PartitionTableStyle.Mbr && selected.Count > 4)
        {
            return LayoutPlan.Fail("MBR disks can hold four primary partitions. Deselect some, or clone from a GPT disk.");
        }

        var warning = geometry.Style == PartitionTableStyle.Mbr && destinationSize > DiskGeometry.MbrLimit
            ? "MBR cannot address space beyond 2 TiB. Extra destination space will stay unused."
            : null;

        var planned = new List<PlannedPartition>(selected.Count);
        var cursor = geometry.FirstUsableByte;
        for (var i = 0; i < selected.Count; i++)
        {
            var partition = selected[i];
            if (partition.LengthBytes == 0)
                return LayoutPlan.Fail($"{partition.DisplayName} has no size.");

            var start = DiskGeometry.AlignUp(cursor, DiskGeometry.Alignment);
            if (start % (ulong)destinationSectorSize != 0)
                start = DiskGeometry.AlignUp(start, (ulong)destinationSectorSize);

            var length = DiskGeometry.AlignUp(partition.LengthBytes, (ulong)destinationSectorSize);
            var last = i == selected.Count - 1;
            var expanded = false;
            if (last && expandLast)
            {
                if (geometry.LastUsableExclusive < start)
                    return LayoutPlan.Fail(TooSmall(destinationSize, start + length));
                var grown = geometry.LastUsableExclusive - start;
                grown -= grown % (ulong)destinationSectorSize;
                if (grown < length)
                    return LayoutPlan.Fail(TooSmall(destinationSize, start + length));
                length = grown;
                expanded = length > partition.LengthBytes;
            }

            if (start + length > geometry.LastUsableExclusive)
                return LayoutPlan.Fail(TooSmall(destinationSize, start + length));

            planned.Add(new PlannedPartition(
                partition.Number,
                partition.OffsetBytes,
                start,
                partition.LengthBytes,
                length,
                expanded,
                partition.Kind,
                partition.Label,
                partition.FileSystem,
                partition.MountPoint,
                partition.IsBoot));
            cursor = start + length;
        }

        return new LayoutPlan(true, null, warning, geometry, planned);
    }

    private static string TooSmall(ulong destinationSize, ulong neededEnd) =>
        $"Destination is {ByteSize.Format(destinationSize)}; the selected partitions need a disk that reaches {ByteSize.Format(neededEnd)}. Choose a larger disk or fewer partitions. lethaldupe does not shrink filesystems.";
}
