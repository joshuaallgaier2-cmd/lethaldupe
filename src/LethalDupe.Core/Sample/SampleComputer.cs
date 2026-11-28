namespace LethalDupe.Core;

/// <summary>
/// In-memory disks used by <c>--sample</c> and the self-test. Nothing here opens a real device.
/// </summary>
public sealed class SampleComputer
{
    public const long MarkerCluster = 1000;
    public const long UnusedCluster = 800;
    private readonly Dictionary<string, SparseBlockDevice> _devices;

    private SampleComputer(
        IReadOnlyList<PhysicalDisk> disks,
        Dictionary<string, SparseBlockDevice> devices,
        int ntfsPartitionNumber,
        ulong ntfsOffset)
    {
        Disks = disks;
        _devices = devices;
        NtfsPartitionNumber = ntfsPartitionNumber;
        NtfsOffset = ntfsOffset;
        Mounts =
        [
            new MountedVolume(disks[0].Id, @"C:\", disks[0].Id + "p2"),
            new MountedVolume(disks[^1].Id, @"E:\", disks[^1].Id + "p1"),
        ];
    }

    public IReadOnlyList<PhysicalDisk> Disks { get; }
    public IReadOnlyList<MountedVolume> Mounts { get; }
    public string SystemDrive => @"C:\";
    public int NtfsPartitionNumber { get; }
    public ulong NtfsOffset { get; }
    public PhysicalDisk SystemDisk => Disks[0];
    public PhysicalDisk TooSmallDisk => Disks[1];
    public PhysicalDisk TargetDisk => Disks[2];

    public static SampleComputer CreateDemo() =>
        Create(32UL * 1024 * 1024 * 1024, 8UL * 1024 * 1024 * 1024, 64UL * 1024 * 1024 * 1024);

    public static SampleComputer CreateSmall() =>
        Create(64UL * 1024 * 1024, 16UL * 1024 * 1024, 96UL * 1024 * 1024);

    public static SampleComputer Create(ulong systemBytes, ulong smallBytes, ulong targetBytes)
    {
        var systemDevice = new SparseBlockDevice(systemBytes, 512, name: "sample:nvme0");
        var geometry = DiskGeometry.Create(systemBytes, 512, PartitionTableStyle.Gpt);
        var efiLength = Fit(systemBytes / 10);
        var recoveryLength = Fit(systemBytes / 10);
        var efiStart = geometry.FirstUsableByte;
        var recoveryStart = DiskGeometry.AlignDown(geometry.LastUsableExclusive - recoveryLength, DiskGeometry.Alignment);
        var ntfsStart = efiStart + efiLength;
        if (recoveryStart <= ntfsStart + DiskGeometry.Alignment * 4)
            throw new InvalidOperationException("Sample disk is too small to build a synthetic NTFS volume.");
        var ntfsLength = recoveryStart - ntfsStart;
        var volume = SyntheticNtfs.Write(systemDevice, ntfsStart, ntfsLength, [MarkerCluster, MarkerCluster + 1, 1500]);
        if (!volume.UsedClusters.Contains(MarkerCluster) || volume.UsedClusters.Contains(UnusedCluster))
            throw new InvalidOperationException("Synthetic NTFS marker clusters were not laid out as expected.");

        var system = new PhysicalDisk
        {
            Id = "sample:nvme0",
            DevicePath = "sample:nvme0",
            Model = "SAMPLE NVMe System Disk",
            Serial = "SAMPLE-SYSTEM",
            SizeBytes = systemBytes,
            SectorSize = 512,
            Bus = "NVMe",
            IsRemovable = false,
            IsSystemDisk = true,
            IsBootDisk = true,
            TableStyle = PartitionTableStyle.Gpt,
            Partitions =
            [
                Partition(1, efiStart, efiLength, "EFI", null, "FAT32", null, PartitionKind.EfiSystem, boot: true),
                Partition(2, ntfsStart, ntfsLength, "Windows", @"C:\", "NTFS", (ulong)volume.UsedClusters.Count * (ulong)volume.ClusterSize, PartitionKind.MicrosoftBasicData, system: true),
                Partition(3, recoveryStart, recoveryLength, "Recovery", null, null, null, PartitionKind.Recovery),
            ],
        };

        var small = new PhysicalDisk
        {
            Id = "sample:sda",
            DevicePath = "sample:sda",
            Model = "SAMPLE Small SATA Disk",
            Serial = "SAMPLE-SMALL",
            SizeBytes = smallBytes,
            SectorSize = 512,
            Bus = "SATA",
            IsRemovable = false,
            IsSystemDisk = false,
            IsBootDisk = false,
            TableStyle = PartitionTableStyle.Gpt,
            Partitions = [Partition(1, 1024 * 1024, smallBytes / 2, "Too small", null, "NTFS", null, PartitionKind.MicrosoftBasicData)],
        };

        var target = new PhysicalDisk
        {
            Id = "sample:usb0",
            DevicePath = "sample:usb0",
            Model = "SAMPLE USB Target",
            Serial = "SAMPLE-USB",
            SizeBytes = targetBytes,
            SectorSize = 512,
            Bus = "USB",
            IsRemovable = true,
            IsSystemDisk = false,
            IsBootDisk = false,
            TableStyle = PartitionTableStyle.Gpt,
            Partitions = [Partition(1, 1024 * 1024, targetBytes / 2, "Old files", @"E:\", "NTFS", targetBytes / 4, PartitionKind.MicrosoftBasicData)],
        };

        return new SampleComputer(
            [system, small, target],
            new Dictionary<string, SparseBlockDevice>
            {
                [system.Id] = systemDevice,
                [small.Id] = new SparseBlockDevice(smallBytes, 512, name: small.Id),
                [target.Id] = new SparseBlockDevice(targetBytes, 512, name: target.Id),
            },
            2,
            ntfsStart);
    }

    public IBlockDevice Open(PhysicalDisk disk) =>
        _devices.TryGetValue(disk.Id, out var device)
            ? device
            : throw new DiskOperationException($"Sample mode has no device named {disk.Id}.");

    private static ulong Fit(ulong bytes)
    {
        var aligned = DiskGeometry.AlignDown(bytes, DiskGeometry.Alignment);
        return Math.Max(aligned, DiskGeometry.Alignment);
    }

    private static DiskPartition Partition(
        int number,
        ulong offset,
        ulong length,
        string label,
        string? mount,
        string? fileSystem,
        ulong? used,
        PartitionKind kind,
        bool boot = false,
        bool system = false) => new()
    {
        Number = number,
        OffsetBytes = offset,
        LengthBytes = length,
        Label = label,
        MountPoint = mount,
        FileSystem = fileSystem,
        UsedBytes = used,
        Kind = kind,
        IsBoot = boot,
        IsSystem = system,
    };
}

public static class SelfTest
{
    public static int Run(TextWriter output)
    {
        try
        {
            if (Crc32Util.Compute("123456789"u8) != 0xCBF43926)
                throw new InvalidOperationException("CRC32 check vector failed.");
            output.WriteLine("crc32 ok");

            var machine = SampleComputer.CreateSmall();
            RefuseSystemDisk(machine);
            output.WriteLine("system-disk guard ok");
            CloneAndCheckUnused(machine);
            output.WriteLine("smart clone ok");
            RoundTripImage(machine);
            output.WriteLine("image roundtrip ok");
            output.WriteLine("lethaldupe self-test passed");
            return 0;
        }
        catch (Exception ex)
        {
            output.WriteLine("lethaldupe self-test failed");
            output.WriteLine(ex);
            return 1;
        }
    }

    private static void RefuseSystemDisk(SampleComputer machine)
    {
        var destination = machine.Open(machine.SystemDisk);
        var before = new byte[512];
        destination.Read(0, before);
        var request = Request(machine, machine.TargetDisk, machine.SystemDisk, confirm: machine.SystemDisk.Id, erase: true, live: true);
        try
        {
            CloneWorkflow.Execute(request, machine.Open(machine.TargetDisk), destination, NullLog.Instance, null, CancellationToken.None);
            throw new InvalidOperationException("Cloning onto the system disk was allowed.");
        }
        catch (SafetyException)
        {
        }

        var after = new byte[512];
        destination.Read(0, after);
        if (!before.AsSpan().SequenceEqual(after))
            throw new InvalidOperationException("A refused clone modified the destination.");
    }

    private static void CloneAndCheckUnused(SampleComputer machine)
    {
        var plan = LayoutPlanner.Plan(
            machine.SystemDisk,
            machine.TargetDisk.SizeBytes,
            512,
            [1, 2, 3],
            expandLast: true);
        if (!plan.Ok)
            throw new InvalidOperationException(plan.Error);
        var ntfs = plan.Partitions.Single(p => p.SourceNumber == machine.NtfsPartitionNumber);
        var unusedAt = ntfs.DestOffset + SampleComputer.UnusedCluster * 4096;
        var markerAt = ntfs.DestOffset + SampleComputer.MarkerCluster * 4096;
        var target = machine.Open(machine.TargetDisk);
        target.Write(unusedAt, new byte[] { 0xEE, 0xEE, 0xEE, 0xEE });
        CloneWorkflow.Execute(
            Request(machine, machine.SystemDisk, machine.TargetDisk, machine.TargetDisk.Id, erase: true, live: true),
            machine.Open(machine.SystemDisk),
            target,
            NullLog.Instance,
            null,
            CancellationToken.None);
        var unused = new byte[4];
        var marker = new byte[4];
        target.Read(unusedAt, unused);
        target.Read(markerAt, marker);
        if (!unused.All(b => b == 0xEE))
            throw new InvalidOperationException("Smart copy wrote into a free NTFS cluster.");
        if (!marker.All(b => b == 0x5A))
            throw new InvalidOperationException("Smart copy dropped a used NTFS cluster.");
    }

    private static void RoundTripImage(SampleComputer machine)
    {
        var image = new MemoryStream();
        DiskImage.Write(
            image,
            new ImageWriteRequest
            {
                Source = machine.SystemDisk,
                SelectedPartitionNumbers = [machine.NtfsPartitionNumber],
                WholeDisk = false,
                SmartCopy = true,
                AcknowledgeLiveSource = true,
                Mounts = machine.Mounts,
                SystemDrive = machine.SystemDrive,
            },
            machine.Open(machine.SystemDisk),
            NullLog.Instance,
            null,
            CancellationToken.None);
        var contents = DiskImage.Read(image);
        if (contents.Partitions.Count != 1 || contents.Extents.Count == 0)
            throw new InvalidOperationException("Image contents were empty.");

        var restoreTarget = machine.TooSmallDisk.SizeBytes > contents.Partitions[0].Length
            ? machine.TooSmallDisk
            : machine.TargetDisk;
        if (restoreTarget.Id == machine.TargetDisk.Id)
        {
            // The target was already cloned. Restore onto a fresh sparse device of the same advertised size
            // by reusing the too-small disk only when it fits; otherwise restore back onto the target.
        }

        var fresh = new SparseBlockDevice(machine.TargetDisk.SizeBytes, 512, name: "restore");
        var destination = machine.TargetDisk with { Id = "sample:restore", DevicePath = "sample:restore", IsSystemDisk = false, IsBootDisk = false };
        DiskImage.Restore(
            image,
            fresh,
            new RestoreRequest
            {
                Destination = destination,
                SelectedPartitionNumbers = [machine.NtfsPartitionNumber],
                ExpandLastPartition = false,
                Verify = true,
                AcknowledgeErase = true,
                ConfirmationText = destination.Id,
                Mounts = [],
                SystemDrive = machine.SystemDrive,
            },
            NullLog.Instance,
            null,
            CancellationToken.None);
        var marker = new byte[4];
        var plan = LayoutPlanner.Plan(DiskFrom(contents, machine), destination.SizeBytes, 512, [machine.NtfsPartitionNumber], false);
        if (!plan.Ok)
            throw new InvalidOperationException(plan.Error);
        fresh.Read(plan.Partitions[0].DestOffset + SampleComputer.MarkerCluster * 4096, marker);
        if (!marker.All(b => b == 0x5A))
            throw new InvalidOperationException("Restored image lost the NTFS marker cluster.");
    }

    private static PhysicalDisk DiskFrom(ImageContents contents, SampleComputer machine) => machine.SystemDisk with
    {
        Partitions = contents.Partitions.Select(p => new DiskPartition
        {
            Number = p.Number,
            OffsetBytes = p.Offset,
            LengthBytes = p.Length,
            Label = p.Label,
            FileSystem = p.FileSystem,
            Kind = p.Kind,
        }).ToList(),
    };

    private static CloneRequest Request(SampleComputer machine, PhysicalDisk source, PhysicalDisk destination, string confirm, bool erase, bool live) =>
        new()
        {
            Source = source,
            Destination = destination,
            SelectedPartitionNumbers = source.Partitions.Select(p => p.Number).ToList(),
            WholeDisk = false,
            SmartCopy = true,
            Verify = true,
            ExpandLastPartition = true,
            AcknowledgeErase = erase,
            AcknowledgeLiveSource = live,
            ConfirmationText = confirm,
            Mounts = machine.Mounts,
            SystemDrive = machine.SystemDrive,
        };
}
