namespace LethalDupe.Core;

public enum SafetyCode
{
    SourceEqualsDestination,
    DestinationIsSystemDisk,
    DestinationTooSmall,
    SectorSizeMismatch,
    NoPartitionsSelected,
    ConfirmationMismatch,
    EraseNotAcknowledged,
    LiveSourceNotAcknowledged,
    PartitionMissing,
}

public sealed record SafetyIssue(SafetyCode Code, string Message);

public sealed class SafetyReport
{
    public SafetyReport(IReadOnlyList<SafetyIssue> issues) => Issues = issues;
    public IReadOnlyList<SafetyIssue> Issues { get; }
    public bool Ok => Issues.Count == 0;
    public string Summary => string.Join(Environment.NewLine, Issues.Select(i => i.Message));
}

public sealed class SafetyException : Exception
{
    public SafetyException(SafetyReport report) : base(report.Summary.Length == 0 ? "The operation was refused." : report.Summary)
        => Report = report;

    public SafetyReport Report { get; }
}

public sealed record CloneRequest
{
    public required PhysicalDisk Source { get; init; }
    public required PhysicalDisk Destination { get; init; }
    public required IReadOnlyList<int> SelectedPartitionNumbers { get; init; }
    public required bool WholeDisk { get; init; }
    public required bool SmartCopy { get; init; }
    public required bool Verify { get; init; }
    public required bool ExpandLastPartition { get; init; }
    public required bool AcknowledgeErase { get; init; }
    public required bool AcknowledgeLiveSource { get; init; }
    public required string ConfirmationText { get; init; }
    public required IReadOnlyList<MountedVolume> Mounts { get; init; }
    public string? SystemDrive { get; init; }
}

public static class CloneSafety
{
    public static SafetyReport Evaluate(CloneRequest request)
    {
        var issues = new List<SafetyIssue>();
        if (DiskIdentity.SameDevice(request.Source, request.Destination))
        {
            issues.Add(new SafetyIssue(
                SafetyCode.SourceEqualsDestination,
                "The source and destination are the same disk. Choose a different destination."));
        }

        if (request.Destination.IsSystemDisk || request.Destination.IsBootDisk
            || MountRules.DiskHostsProtectedMount(request.Destination.Id, request.Mounts, request.SystemDrive))
        {
            issues.Add(new SafetyIssue(
                SafetyCode.DestinationIsSystemDisk,
                $"{request.Destination.Id} is the system or boot disk. lethaldupe will not erase the disk this computer is running from."));
        }

        if (request.Source.SectorSize <= 0 || request.Destination.SectorSize <= 0
            || request.Source.SectorSize != request.Destination.SectorSize)
        {
            issues.Add(new SafetyIssue(
                SafetyCode.SectorSizeMismatch,
                $"Source sectors are {request.Source.SectorSize} bytes and destination sectors are {request.Destination.SectorSize} bytes. lethaldupe will not clone across different sector sizes."));
        }

        if (SourceIsLive(request) && !request.AcknowledgeLiveSource)
        {
            issues.Add(new SafetyIssue(
                SafetyCode.LiveSourceNotAcknowledged,
                "The source disk is in use. Confirm that a live copy may be crash-consistent before continuing."));
        }

        if (!request.AcknowledgeErase)
        {
            issues.Add(new SafetyIssue(
                SafetyCode.EraseNotAcknowledged,
                "Confirm that the destination disk will be permanently erased."));
        }

        var expected = request.Destination.Id.Trim();
        var typed = (request.ConfirmationText ?? "").Trim();
        if (!string.Equals(typed, expected, StringComparison.Ordinal))
        {
            issues.Add(new SafetyIssue(
                SafetyCode.ConfirmationMismatch,
                $"Type the destination exactly: {expected}"));
        }

        if (issues.Any(i => i.Code is SafetyCode.SourceEqualsDestination or SafetyCode.SectorSizeMismatch))
            return new SafetyReport(issues);

        if (request.WholeDisk)
        {
            if (request.Source.SizeBytes != request.Destination.SizeBytes)
            {
                issues.Add(new SafetyIssue(
                    SafetyCode.DestinationTooSmall,
                    $"Whole-disk copy needs a destination of the same size ({ByteSize.Format(request.Source.SizeBytes)}). This destination is {ByteSize.Format(request.Destination.SizeBytes)}. Use partition copy instead."));
            }
        }
        else if (request.SelectedPartitionNumbers.Count == 0)
        {
            issues.Add(new SafetyIssue(
                SafetyCode.NoPartitionsSelected,
                "Select at least one partition."));
        }
        else if (request.Source.SectorSize == request.Destination.SectorSize && request.Source.SectorSize > 0)
        {
            var plan = LayoutPlanner.Plan(
                request.Source,
                request.Destination.SizeBytes,
                request.Destination.SectorSize,
                request.SelectedPartitionNumbers,
                request.ExpandLastPartition);
            if (!plan.Ok)
            {
                issues.Add(new SafetyIssue(SafetyCode.DestinationTooSmall, plan.Error ?? "The destination cannot hold the selected partitions."));
            }
        }

        return new SafetyReport(issues);
    }

    public static bool SourceIsLive(CloneRequest request)
    {
        if (request.Source.IsSystemDisk || request.Source.IsBootDisk)
            return true;
        if (request.WholeDisk)
        {
            return request.Mounts.Any(m =>
                string.Equals(m.DiskId, request.Source.Id, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(m.MountPoint));
        }

        var selected = request.SelectedPartitionNumbers.ToHashSet();
        foreach (var partition in request.Source.Partitions)
        {
            if (!selected.Contains(partition.Number) || string.IsNullOrWhiteSpace(partition.MountPoint))
                continue;
            return true;
        }

        return request.Mounts.Any(m =>
            string.Equals(m.DiskId, request.Source.Id, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(m.MountPoint)
            && selected.Count > 0);
    }
}
