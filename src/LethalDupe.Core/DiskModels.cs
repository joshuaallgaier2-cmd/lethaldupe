namespace LethalDupe.Core;

public enum PartitionTableStyle
{
    Unknown = 0,
    Mbr = 1,
    Gpt = 2,
}

public enum PartitionKind
{
    Unknown = 0,
    EfiSystem = 1,
    MicrosoftReserved = 2,
    MicrosoftBasicData = 3,
    LinuxFilesystem = 4,
    AppleApfs = 5,
    Recovery = 6,
}

/// <summary>One partition or volume region on a physical disk.</summary>
public sealed record DiskPartition
{
    public required int Number { get; init; }
    public required ulong OffsetBytes { get; init; }
    public required ulong LengthBytes { get; init; }
    public string? Label { get; init; }
    public string? MountPoint { get; init; }
    public string? FileSystem { get; init; }
    public ulong? UsedBytes { get; init; }
    public PartitionKind Kind { get; init; } = PartitionKind.Unknown;
    public bool IsBoot { get; init; }
    public bool IsSystem { get; init; }

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Label))
                return Label!;
            if (!string.IsNullOrWhiteSpace(MountPoint))
                return MountPoint!;
            return FileSystem ?? $"Partition {Number}";
        }
    }
}

/// <summary>A physical disk as lethaldupe shows and clones it.</summary>
public sealed record PhysicalDisk
{
    public required string Id { get; init; }
    public required string DevicePath { get; init; }
    public required string Model { get; init; }
    public string Serial { get; init; } = "";
    public required ulong SizeBytes { get; init; }
    public required int SectorSize { get; init; }
    public required string Bus { get; init; }
    public required bool IsRemovable { get; init; }
    public required bool IsSystemDisk { get; init; }
    public required bool IsBootDisk { get; init; }
    public required PartitionTableStyle TableStyle { get; init; }
    public required IReadOnlyList<DiskPartition> Partitions { get; init; }

    public bool IsProtectedDestination => IsSystemDisk || IsBootDisk;
}

/// <summary>A filesystem currently mounted from a disk lethaldupe can see.</summary>
public sealed record MountedVolume(string DiskId, string MountPoint, string Device);

public enum LogSeverity
{
    Info,
    Warning,
    Error,
}

public interface IOperationLog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

public sealed class NullLog : IOperationLog
{
    public static readonly NullLog Instance = new();
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message) { }
}

public sealed class ListLog : IOperationLog
{
    public List<string> Lines { get; } = [];
    public void Info(string message) => Lines.Add("I " + message);
    public void Warn(string message) => Lines.Add("W " + message);
    public void Error(string message) => Lines.Add("E " + message);
}

public sealed record OperationProgress(
    double Fraction,
    ulong BytesDone,
    ulong BytesTotal,
    double BytesPerSecond,
    TimeSpan Elapsed,
    TimeSpan? Remaining,
    string Stage);

public sealed class DiskOperationException : Exception
{
    public DiskOperationException(string message) : base(message) { }
    public DiskOperationException(string message, Exception inner) : base(message, inner) { }
}

public static class DiskIdentity
{
    public static bool SameDevice(PhysicalDisk a, PhysicalDisk b)
    {
        if (string.Equals(a.DevicePath, b.DevicePath, StringComparison.OrdinalIgnoreCase))
            return true;
        return a.Id.Length > 0 && string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
    }

    public static bool SnapshotMatches(PhysicalDisk expected, PhysicalDisk current) =>
        string.Equals(expected.DevicePath, current.DevicePath, StringComparison.OrdinalIgnoreCase)
        && expected.SizeBytes == current.SizeBytes
        && string.Equals(expected.Serial ?? "", current.Serial ?? "", StringComparison.OrdinalIgnoreCase)
        && string.Equals(expected.Model ?? "", current.Model ?? "", StringComparison.OrdinalIgnoreCase);

    public static void EnsureReportedSize(ulong expected, ulong actual, string path)
    {
        if (expected != 0 && actual != 0 && expected != actual)
        {
            throw new DiskOperationException(
                $"Device {path} reports {ByteSize.Format(actual)}, but lethaldupe expected {ByteSize.Format(expected)}. The disk may have been replaced. Refresh and start again.");
        }
    }
}
