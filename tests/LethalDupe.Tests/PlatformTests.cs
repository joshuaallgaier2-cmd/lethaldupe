using LethalDupe.Core;
using LethalDupe.Platform;

namespace LethalDupe.Tests;

public class PlatformParserTests
{
    [Theory]
    [InlineData("/dev/sda1", "/dev/sda")]
    [InlineData("/dev/sda", "/dev/sda")]
    [InlineData("/dev/nvme0n1p1", "/dev/nvme0n1")]
    [InlineData("/dev/nvme0n1", "/dev/nvme0n1")]
    [InlineData("/dev/nvme0n1p12", "/dev/nvme0n1")]
    [InlineData("/dev/mmcblk0p2", "/dev/mmcblk0")]
    [InlineData("/dev/vda2", "/dev/vda")]
    public void LinuxNamesStripOnlyThePartitionSuffix(string path, string disk) =>
        Assert.Equal(disk, LinuxDeviceNames.DiskPath(path));

    [Fact]
    public void LvmSlaveResolvesToThePhysicalDisk()
    {
        string? Link(string path) => path == "/dev/mapper/root" ? "../dm-0" : null;
        IEnumerable<string> Slaves(string name) => name == "dm-0" ? ["sda2"] : [];
        var resolved = LinuxSystemDisks.FollowLinks("/dev/mapper/root", Link);
        Assert.Equal("/dev/dm-0", resolved);
        var disks = LinuxSystemDisks.ResolvePhysical(resolved, Slaves);
        Assert.Equal("/dev/sda", Assert.Single(disks));
        var protectedDisks = LinuxSystemDisks.ProtectedDisks([(resolved, "/"), ("/dev/sdb1", "/home")], Slaves);
        Assert.Contains("/dev/sda", protectedDisks);
        Assert.DoesNotContain("/dev/sdb", protectedDisks);
    }

    [Fact]
    public void LsblkMarksTheDiskThatHoldsRoot()
    {
        const string json = """
        {
          "blockdevices": [
            {
              "name": "nvme0n1",
              "path": "/dev/nvme0n1",
              "size": 100000000000,
              "type": "disk",
              "model": "Samsung SSD 980",
              "vendor": "NVMe",
              "tran": "nvme",
              "serial": "S123",
              "pttype": "gpt",
              "log-sec": "512",
              "children": [
                {
                  "name": "nvme0n1p1",
                  "path": "/dev/nvme0n1p1",
                  "size": 104857600,
                  "start": 2048,
                  "type": "part",
                  "fstype": "vfat",
                  "label": "EFI",
                  "mountpoint": "/boot/efi",
                  "parttype": "c12a7328-f81f-11d2-ba4b-00a0c93ec93b"
                },
                {
                  "name": "nvme0n1p2",
                  "path": "/dev/nvme0n1p2",
                  "size": 90000000000,
                  "start": 206848,
                  "type": "part",
                  "fstype": "ext4",
                  "label": "root",
                  "mountpoint": "/"
                }
              ]
            },
            {
              "name": "loop0",
              "path": "/dev/loop0",
              "size": 1000,
              "type": "loop"
            }
          ]
        }
        """;
        var inventory = LsblkParser.Parse(json);
        var disk = Assert.Single(inventory.Disks);
        Assert.True(disk.IsSystemDisk);
        Assert.Equal("NVMe", disk.Bus);
        Assert.Equal(2, disk.Partitions.Count);
        Assert.Equal(2048UL * 512, disk.Partitions[0].OffsetBytes);
        Assert.Equal(PartitionKind.EfiSystem, disk.Partitions[0].Kind);
        Assert.Equal("/", disk.Partitions[1].MountPoint);
    }

    [Fact]
    public void DfParserReadsUsedBytes()
    {
        const string text = """
        Filesystem     1B-blocks         Used    Available Use% Mounted on
        /dev/nvme0n1p2 90000000000 18000000000  72000000000  20% /
        /dev/sdb1       1000000000    250000000    750000000  25% /mnt/backup files
        """;
        var used = DfParser.ParseUsedBytes(text);
        Assert.Equal(18000000000UL, used["/"]);
        Assert.Equal(250000000UL, used["/mnt/backup files"]);
    }

    [Fact]
    public void MountRulesProtectSystemPathsAndTheWindowsDrive()
    {
        Assert.True(MountRules.IsProtected("/", null));
        Assert.True(MountRules.IsProtected("/boot/efi", null));
        Assert.True(MountRules.IsProtected(@"C:\", @"C:\"));
        Assert.False(MountRules.IsProtected("/mnt/backup", @"C:\"));
        Assert.False(MountRules.IsProtected(@"D:\", @"C:\"));
    }

    [Fact]
    public void DiskutilReadsOffsetsAndTheApfsPhysicalStore()
    {
        const string list = """
        <plist><dict>
          <key>AllDisksAndPartitions</key>
          <array>
            <dict>
              <key>DeviceIdentifier</key><string>disk0</string>
              <key>Content</key><string>GUID_partition_scheme</string>
              <key>Size</key><integer>251000193024</integer>
              <key>Partitions</key>
              <array>
                <dict>
                  <key>DeviceIdentifier</key><string>disk0s1</string>
                  <key>Content</key><string>EFI</string>
                  <key>Size</key><integer>314572800</integer>
                </dict>
                <dict>
                  <key>DeviceIdentifier</key><string>disk0s2</string>
                  <key>Content</key><string>Apple_APFS</string>
                  <key>Size</key><integer>250000000000</integer>
                </dict>
              </array>
            </dict>
            <dict>
              <key>DeviceIdentifier</key><string>disk3</string>
              <key>Content</key><string>Apple_APFS</string>
              <key>Size</key><integer>250000000000</integer>
            </dict>
          </array>
        </dict></plist>
        """;
        var info = new Dictionary<string, string>
        {
            ["disk0"] = """
                Device / Media Name:   APPLE SSD
                Protocol:              PCI-Express
                Disk Size:             251.0 GB (251000193024 Bytes)
                Device Block Size:     4096 Bytes
                Removable Media:       Fixed
                """,
            ["disk0s1"] = """
                Partition Type:        EFI
                Partition Offset:      24576 Bytes (6 4096-Byte-Device-Blocks)
                Disk Size:             314.6 MB (314572800 Bytes)
                Name (User Visible):   MS-DOS (FAT32)
                Volume Name:           EFI
                Mount Point:           Not applicable
                """,
            ["disk0s2"] = """
                Partition Type:        Apple_APFS
                Partition Offset:      314597376 Bytes
                Disk Size:             250.0 GB (250000000000 Bytes)
                Volume Name:           Not applicable
                """,
        };
        const string bootInfo = """
            Device Identifier:     disk3s1
            Part of Whole:         disk3
            Mount Point:           /
            """;
        const string apfs = """
            +-> Container disk3
            |   APFS Container Reference: disk3
            +-< Physical Store disk0s2
            """;
        Assert.Equal("disk0", DiskutilText.BootDisk(bootInfo, apfs));
        var inventory = DiskutilListParser.Parse(list, info, "disk0");
        var disk = Assert.Single(inventory.Disks);
        Assert.Equal("/dev/rdisk0", disk.DevicePath);
        Assert.True(disk.IsSystemDisk);
        Assert.Equal(4096, disk.SectorSize);
        Assert.Equal(24576UL, disk.Partitions[0].OffsetBytes);
        Assert.Equal(PartitionKind.EfiSystem, disk.Partitions[0].Kind);
        Assert.Equal(PartitionKind.AppleApfs, disk.Partitions[1].Kind);
        Assert.Equal("PCI-Express", disk.Bus);
    }

    [Fact]
    public void WindowsLayoutParserReadsAGptEntry()
    {
        var buffer = new byte[48 + 144];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), 1);
        var entry = buffer.AsSpan(48);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(entry.Slice(8), 1048576);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(entry.Slice(16), 8192);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(entry.Slice(24), 2);
        PartitionTypes.MicrosoftBasicData.TryWriteBytes(entry.Slice(32, 16));
        System.Text.Encoding.Unicode.GetBytes("Windows", entry.Slice(72, 72));
        var parsed = WindowsDriveLayoutParser.Parse(buffer);
        Assert.Equal(PartitionTableStyle.Gpt, parsed.Style);
        var partition = Assert.Single(parsed.Partitions);
        Assert.Equal(2, partition.Number);
        Assert.Equal(1048576UL, partition.Offset);
        Assert.Equal(PartitionKind.MicrosoftBasicData, partition.Kind);
        Assert.Equal("Windows", partition.Name);
    }

    [Fact]
    public void VolumeExtentParserReadsThePaddedStruct()
    {
        var buffer = new byte[32];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(16), 4096);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(24), 1000);
        var extent = Assert.Single(VolumeExtentParser.Parse(buffer));
        Assert.Equal(2u, extent.DiskNumber);
        Assert.Equal(4096UL, extent.Offset);
        Assert.Equal(1000UL, extent.Length);
    }

    [Fact]
    public void SnapshotMatchDetectsASwappedDisk()
    {
        var expected = new PhysicalDisk
        {
            Id = "PhysicalDrive1",
            DevicePath = @"\\.\PhysicalDrive1",
            Model = "USB Disk",
            Serial = "ABC",
            SizeBytes = 1000,
            SectorSize = 512,
            Bus = "USB",
            IsRemovable = true,
            IsSystemDisk = false,
            IsBootDisk = false,
            TableStyle = PartitionTableStyle.Gpt,
            Partitions = [],
        };
        Assert.True(DiskIdentity.SnapshotMatches(expected, expected with { Partitions = [] }));
        Assert.False(DiskIdentity.SnapshotMatches(expected, expected with { Serial = "OTHER" }));
        Assert.Throws<DiskOperationException>(() => DiskIdentity.EnsureReportedSize(1000, 2000, expected.DevicePath));
    }
}
