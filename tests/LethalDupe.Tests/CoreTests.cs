using LethalDupe.Core;

namespace LethalDupe.Tests;

public class FormattingTests
{
    [Fact]
    public void ByteSize_UsesBinaryUnits()
    {
        Assert.Equal("0 B", ByteSize.Format(0));
        Assert.Equal("512 B", ByteSize.Format(512));
        Assert.Equal("1 KB", ByteSize.Format(1024));
        Assert.Equal("1.5 KB", ByteSize.Format(1536));
        Assert.Equal("1 GB", ByteSize.Format(1024UL * 1024 * 1024));
    }

    [Fact]
    public void ProgressMath_EstimatesRemainingAfterASample()
    {
        Assert.Null(ProgressMath.EstimateRemaining(0, 1000, TimeSpan.FromSeconds(2)));
        var eta = ProgressMath.EstimateRemaining(500, 1000, TimeSpan.FromSeconds(2));
        Assert.NotNull(eta);
        Assert.InRange(eta!.Value.TotalSeconds, 1.9, 2.1);
    }

    [Fact]
    public void BarLayout_GivesTinySlicesAMinimumWidth()
    {
        var widths = BarLayout.Widths([1, 100, 1], 100, 8);
        Assert.Equal(3, widths.Length);
        Assert.True(widths.All(width => width >= 7.9));
        Assert.InRange(widths.Sum(), 99.9, 100.1);
    }
}

public class SafetyTests
{
    [Fact]
    public void RefusesSameDisk_SystemDestination_SectorMismatch_AndBadConfirmation()
    {
        var source = Disk(id: "PhysicalDrive0", size: 32 * 1024 * 1024, system: true);
        var same = source with { Model = "same" };
        var other = Disk(id: "PhysicalDrive1", size: 64 * 1024 * 1024, system: false);
        var tiny = Disk(id: "PhysicalDrive2", size: 4 * 1024 * 1024, system: false, sector: 4096);

        var sameDisk = Safety(source, same, "PhysicalDrive0");
        Assert.Contains(sameDisk.Issues, issue => issue.Code == SafetyCode.SourceEqualsDestination);

        var system = Safety(other, source, "PhysicalDrive0");
        Assert.Contains(system.Issues, issue => issue.Code == SafetyCode.DestinationIsSystemDisk);

        var sectors = Safety(source with { IsSystemDisk = false, IsBootDisk = false }, tiny, "PhysicalDrive2");
        Assert.Contains(sectors.Issues, issue => issue.Code == SafetyCode.SectorSizeMismatch);

        var typed = Safety(source with { IsSystemDisk = false, IsBootDisk = false }, other, "PhysicalDrive9");
        Assert.Contains(typed.Issues, issue => issue.Code == SafetyCode.ConfirmationMismatch);
    }

    [Fact]
    public void RefusesProtectedMountEvenWhenTheFlagWasMissed()
    {
        var source = Disk("diskA", 32 * 1024 * 1024, system: false);
        var dest = Disk("diskB", 64 * 1024 * 1024, system: false);
        var report = CloneSafety.Evaluate(new CloneRequest
        {
            Source = source,
            Destination = dest,
            SelectedPartitionNumbers = [1],
            WholeDisk = false,
            SmartCopy = true,
            Verify = false,
            ExpandLastPartition = false,
            AcknowledgeErase = true,
            AcknowledgeLiveSource = true,
            ConfirmationText = dest.Id,
            Mounts = [new MountedVolume("diskB", "/boot", "/dev/sdb1")],
            SystemDrive = null,
        });
        Assert.Contains(report.Issues, issue => issue.Code == SafetyCode.DestinationIsSystemDisk);
    }

    [Fact]
    public void RequiresLiveAcknowledgementForMountedSource_AndAllowsIdleDisk()
    {
        var source = Disk("diskA", 32 * 1024 * 1024, system: false, mount: "/mnt/data");
        var dest = Disk("diskB", 64 * 1024 * 1024, system: false);
        var live = CloneSafety.Evaluate(Request(source, dest, dest.Id, erase: true, live: false));
        Assert.Contains(live.Issues, issue => issue.Code == SafetyCode.LiveSourceNotAcknowledged);

        var idle = CloneSafety.Evaluate(Request(source with { Partitions = source.Partitions.Select(p => p with { MountPoint = (string?)null }).ToList() }, dest, dest.Id, erase: true, live: false));
        Assert.DoesNotContain(idle.Issues, issue => issue.Code == SafetyCode.LiveSourceNotAcknowledged);
    }

    [Fact]
    public void WholeDiskRequiresEqualSize()
    {
        var source = Disk("diskA", 32 * 1024 * 1024, false);
        var dest = Disk("diskB", 64 * 1024 * 1024, false);
        var report = CloneSafety.Evaluate(Request(source, dest, dest.Id, true, true) with { WholeDisk = true, SelectedPartitionNumbers = [] });
        Assert.Contains(report.Issues, issue => issue.Code == SafetyCode.DestinationTooSmall);
    }

    [Fact]
    public void RefusedCloneDoesNotModifyDestination()
    {
        var machine = SampleComputer.CreateSmall();
        var dest = new MemoryBlockDevice(64, fill: 0xAB);
        var request = new CloneRequest
        {
            Source = machine.SystemDisk,
            Destination = machine.SystemDisk,
            SelectedPartitionNumbers = [2],
            WholeDisk = false,
            SmartCopy = true,
            Verify = false,
            ExpandLastPartition = false,
            AcknowledgeErase = true,
            AcknowledgeLiveSource = true,
            ConfirmationText = machine.SystemDisk.Id,
            Mounts = machine.Mounts,
            SystemDrive = machine.SystemDrive,
        };
        Assert.Throws<SafetyException>(() => CloneWorkflow.Execute(request, machine.Open(machine.SystemDisk), dest, NullLog.Instance, null, CancellationToken.None));
        Assert.All(dest.Bytes, b => Assert.Equal(0xAB, b));
    }

    private static SafetyReport Safety(PhysicalDisk source, PhysicalDisk destination, string confirmation) =>
        CloneSafety.Evaluate(Request(source, destination, confirmation, erase: true, live: true));

    private static CloneRequest Request(PhysicalDisk source, PhysicalDisk destination, string confirmation, bool erase, bool live) => new()
    {
        Source = source,
        Destination = destination,
        SelectedPartitionNumbers = source.Partitions.Select(p => p.Number).ToList(),
        WholeDisk = false,
        SmartCopy = true,
        Verify = false,
        ExpandLastPartition = false,
        AcknowledgeErase = erase,
        AcknowledgeLiveSource = live,
        ConfirmationText = confirmation,
        Mounts = [],
        SystemDrive = @"C:\",
    };

    private static PhysicalDisk Disk(string id, ulong size, bool system, int sector = 512, string? mount = null) => new()
    {
        Id = id,
        DevicePath = id,
        Model = id,
        SizeBytes = size,
        SectorSize = sector,
        Bus = "SATA",
        IsRemovable = false,
        IsSystemDisk = system,
        IsBootDisk = system,
        TableStyle = PartitionTableStyle.Gpt,
        Partitions =
        [
            new DiskPartition
            {
                Number = 1,
                OffsetBytes = 1024 * 1024,
                LengthBytes = Math.Min(size / 2, 8 * 1024 * 1024),
                FileSystem = "NTFS",
                Label = "Data",
                MountPoint = mount,
                Kind = PartitionKind.MicrosoftBasicData,
            },
        ],
    };
}

public class LayoutTests
{
    [Fact]
    public void PacksOnMegabyteBoundaries_AndExpandsTheLastPartition()
    {
        var source = TwoPartitionDisk(64 * 1024 * 1024);
        var packed = LayoutPlanner.Plan(source, 64 * 1024 * 1024, 512, [1, 2], expandLast: false);
        Assert.True(packed.Ok, packed.Error);
        Assert.Equal(1024UL * 1024, packed.Partitions[0].DestOffset);
        Assert.Equal(source.Partitions[0].LengthBytes, packed.Partitions[0].DestLength);
        Assert.Equal(packed.Partitions[0].DestOffset + packed.Partitions[0].DestLength, packed.Partitions[1].DestOffset);

        var expanded = LayoutPlanner.Plan(source, 128 * 1024 * 1024, 512, [1, 2], expandLast: true);
        Assert.True(expanded.Ok, expanded.Error);
        Assert.True(expanded.Partitions[1].Expanded);
        Assert.True(expanded.Partitions[1].DestLength > expanded.Partitions[1].SourceLength);
        Assert.True(expanded.Partitions[1].DestOffset + expanded.Partitions[1].DestLength <= expanded.Geometry.LastUsableExclusive);
    }

    [Fact]
    public void RefusesADestinationSmallerThanThePartitions()
    {
        var source = TwoPartitionDisk(64 * 1024 * 1024);
        var plan = LayoutPlanner.Plan(source, 8 * 1024 * 1024, 512, [1, 2], false);
        Assert.False(plan.Ok);
        Assert.Contains("larger disk", plan.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MbrRejectsAFifthPartition_AndStopsAtTwoTebibytes()
    {
        var partitions = Enumerable.Range(1, 5).Select(n => new DiskPartition
        {
            Number = n,
            OffsetBytes = (ulong)n * 1024 * 1024,
            LengthBytes = 1024 * 1024,
            FileSystem = "NTFS",
            Kind = PartitionKind.MicrosoftBasicData,
        }).ToList();
        var mbr = new PhysicalDisk
        {
            Id = "mbr",
            DevicePath = "mbr",
            Model = "mbr",
            SizeBytes = 32 * 1024 * 1024,
            SectorSize = 512,
            Bus = "SATA",
            IsRemovable = false,
            IsSystemDisk = false,
            IsBootDisk = false,
            TableStyle = PartitionTableStyle.Mbr,
            Partitions = partitions,
        };
        var tooMany = LayoutPlanner.Plan(mbr, 64 * 1024 * 1024, 512, [1, 2, 3, 4, 5], false);
        Assert.False(tooMany.Ok);

        var one = LayoutPlanner.Plan(mbr with { Partitions = partitions.Take(1).ToList() }, DiskGeometry.MbrLimit + (4UL << 30), 512, [1], true);
        Assert.True(one.Ok, one.Error);
        Assert.NotNull(one.Warning);
        Assert.True(one.Partitions[0].DestOffset + one.Partitions[0].DestLength <= DiskGeometry.MbrLimit);
    }

    private static PhysicalDisk TwoPartitionDisk(ulong size) => new()
    {
        Id = "src",
        DevicePath = "src",
        Model = "src",
        SizeBytes = size,
        SectorSize = 512,
        Bus = "NVMe",
        IsRemovable = false,
        IsSystemDisk = false,
        IsBootDisk = false,
        TableStyle = PartitionTableStyle.Gpt,
        Partitions =
        [
            new DiskPartition { Number = 1, OffsetBytes = 1024 * 1024, LengthBytes = 8 * 1024 * 1024, FileSystem = "FAT32", Label = "EFI", Kind = PartitionKind.EfiSystem },
            new DiskPartition { Number = 2, OffsetBytes = 9 * 1024 * 1024, LengthBytes = 16 * 1024 * 1024, FileSystem = "NTFS", Label = "Windows", Kind = PartitionKind.MicrosoftBasicData },
        ],
    };
}

public class TableTests
{
    [Fact]
    public void Crc32MatchesTheStandardCheckVector()
    {
        Assert.Equal(0xCBF43926u, Crc32Util.Compute("123456789"u8));
    }

    [Fact]
    public void GptHeaderCrcAndBackupSitAtTheEnds()
    {
        var geometry = DiskGeometry.Create(32UL * 1024 * 1024, 512, PartitionTableStyle.Gpt);
        var partition = new PlannedPartition(1, 1024 * 1024, 1024 * 1024, 8 * 1024 * 1024, 8 * 1024 * 1024, false, PartitionKind.EfiSystem, "EFI", "FAT32", null, true);
        var gpt = GptTable.Build(geometry, [partition], Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        Assert.Equal("EFI PART"u8.ToArray(), gpt.Primary.AsSpan(512, 8).ToArray());
        Assert.Equal(0x55, gpt.Primary[510]);
        Assert.Equal(0xAA, gpt.Primary[511]);
        var header = gpt.Primary.AsSpan(512, 92).ToArray();
        var stored = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));
        header.AsSpan(16, 4).Clear();
        Assert.Equal(stored, Crc32Util.Compute(header));
        Assert.Equal(geometry.DiskSize / 512 - 1, gpt.BackupHeaderOffset / 512);
        Assert.Equal("EFI PART"u8.ToArray(), gpt.BackupHeader.AsSpan(0, 8).ToArray());
        var firstLba = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(gpt.Primary.AsSpan(2 * 512 + 32));
        Assert.Equal(2048UL, firstLba);
    }

    [Fact]
    public void MbrWritesBootFlagTypeAndSignature()
    {
        var geometry = DiskGeometry.Create(32UL * 1024 * 1024, 512, PartitionTableStyle.Mbr);
        var partition = new PlannedPartition(1, 1024 * 1024, 1024 * 1024, 8 * 1024 * 1024, 8 * 1024 * 1024, false, PartitionKind.MicrosoftBasicData, "Windows", "NTFS", null, true);
        var mbr = MbrTable.Build(geometry, [partition]);
        Assert.Equal(0x55, mbr[510]);
        Assert.Equal(0xAA, mbr[511]);
        Assert.Equal(0x80, mbr[446]);
        Assert.Equal(0x07, mbr[450]);
        Assert.Equal(2048u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(mbr.AsSpan(454)));
    }
}

public class NtfsTests
{
    [Fact]
    public void SmartCopyReadsOnlyUsedClusters()
    {
        var device = new MemoryBlockDevice(32 * 1024 * 1024, fill: 0x11);
        var volume = SyntheticNtfs.Write(device, 1024 * 1024, 16 * 1024 * 1024, [SampleComputer.MarkerCluster, SampleComputer.MarkerCluster + 1]);
        Assert.Contains(SampleComputer.MarkerCluster, volume.UsedClusters);
        Assert.DoesNotContain(SampleComputer.UnusedCluster, volume.UsedClusters);

        Assert.True(NtfsSmartCopy.TryBuildExtents(device, 1024 * 1024, 16 * 1024 * 1024, 1024 * 1024, out var extents, out var reason), reason);
        Assert.Contains(extents, extent => extent.Length >= 8192 && Covers(extent, 1024 * 1024 + SampleComputer.MarkerCluster * 4096));
        Assert.DoesNotContain(extents, extent => Covers(extent, 1024 * 1024 + SampleComputer.UnusedCluster * 4096));
        Assert.True(extents[0].Length >= 4096 * 4);
    }

    [Fact]
    public void DataRunsRoundTripRelativeOffsets()
    {
        var encoded = NtfsRuns.Encode([(4, 4), (64, 3)]);
        Assert.True(NtfsRuns.TryParse(encoded, out var runs, out var error), error);
        Assert.Equal(2, runs.Count);
        Assert.Equal(4, runs[0].FirstCluster);
        Assert.Equal(64, runs[1].FirstCluster);
        Assert.Equal(3, runs[1].ClusterCount);
    }

    [Fact]
    public void NonNtfsBootSectorIsRejected()
    {
        var device = new MemoryBlockDevice(1024 * 1024, fill: 0x3C);
        Assert.False(NtfsSmartCopy.TryBuildExtents(device, 0, 1024 * 1024, 0, out _, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    private static bool Covers(CopyExtent extent, ulong offset) =>
        offset >= extent.SourceOffset && offset < extent.SourceOffset + extent.Length;
}

public class CloneAndImageTests
{
    [Fact]
    public void SelfTestPasses()
    {
        var writer = new StringWriter();
        var code = SelfTest.Run(writer);
        Assert.True(code == 0, writer.ToString());
    }

    [Fact]
    public void VerifyNoticesATamperedDestination()
    {
        var source = new MemoryBlockDevice(2 * 1024 * 1024, fill: 0x10);
        var dest = new MemoryBlockDevice(2 * 1024 * 1024, fill: 0);
        var extents = new[] { new CopyExtent(0, 0, source.SizeBytes) };
        ExtentCopier.Copy(source, dest, extents, verify: false, NullLog.Instance, null, CancellationToken.None);
        dest.Bytes[100] ^= 0xFF;
        var error = Assert.Throws<DiskOperationException>(() =>
            ExtentCopier.Verify(source, dest, extents, NullLog.Instance, CancellationToken.None));
        Assert.Contains("Verify failed", error.Message);
    }

    [Fact]
    public void RawFallbackCopiesEverySectorWhenTheFilesystemIsNotNtfs()
    {
        var machine = SampleComputer.CreateSmall();
        var log = new ListLog();
        var sourceDisk = machine.SystemDisk with
        {
            Partitions = [machine.SystemDisk.Partitions[0] with { FileSystem = "NTFS", Label = "Not really" }],
        };
        var destDisk = machine.TargetDisk;
        var source = new MemoryBlockDevice((int)sourceDisk.SizeBytes, fill: 0x3C);
        var dest = new MemoryBlockDevice((int)destDisk.SizeBytes, fill: 0);
        CloneWorkflow.Execute(new CloneRequest
        {
            Source = sourceDisk,
            Destination = destDisk,
            SelectedPartitionNumbers = [sourceDisk.Partitions[0].Number],
            WholeDisk = false,
            SmartCopy = true,
            Verify = true,
            ExpandLastPartition = false,
            AcknowledgeErase = true,
            AcknowledgeLiveSource = true,
            ConfirmationText = destDisk.Id,
            Mounts = [],
            SystemDrive = null,
        }, source, dest, log, null, CancellationToken.None);
        Assert.Contains(log.Lines, line => line.Contains("not available", StringComparison.OrdinalIgnoreCase));
        var offset = (int)sourceDisk.Partitions[0].OffsetBytes;
        Assert.Equal(0x3C, dest.Bytes[offset + 128]);
    }

    [Fact]
    public void ImageRoundTripRejectsAForeignFile()
    {
        Assert.Throws<DiskOperationException>(() => DiskImage.Read(new MemoryStream("hello"u8.ToArray())));
    }

    [Fact]
    public void CancelStopsTheCopy()
    {
        var source = new MemoryBlockDevice(4 * 1024 * 1024, fill: 1);
        var dest = new MemoryBlockDevice(4 * 1024 * 1024);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            ExtentCopier.Copy(source, dest, [new CopyExtent(0, 0, source.SizeBytes)], false, NullLog.Instance, null, cancel.Token));
    }
}
