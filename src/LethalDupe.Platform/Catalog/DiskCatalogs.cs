using System.Runtime.Versioning;

namespace LethalDupe.Platform;

public static class HostDisks
{
    public static DiskInventory List()
    {
        if (OperatingSystem.IsWindows())
            return WindowsDiskCatalog.List();
        if (OperatingSystem.IsLinux())
            return LinuxDiskCatalog.List();
        if (OperatingSystem.IsMacOS())
            return MacOsDiskCatalog.List();
        throw new PlatformNotSupportedException("lethaldupe supports Windows, Linux, and macOS.");
    }

    public static IBlockDevice Open(PhysicalDisk disk, bool write)
    {
        if (OperatingSystem.IsWindows())
            return WindowsBlockDevice.Open(disk, write);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            return UnixBlockDevice.Open(disk, write);
        throw new PlatformNotSupportedException("lethaldupe supports Windows, Linux, and macOS.");
    }
}

public static class LinuxDiskCatalog
{
    public static DiskInventory List()
    {
        var json = ProcessText.TryRun("lsblk", "-J -b -o NAME,PATH,SIZE,TYPE,FSTYPE,LABEL,MOUNTPOINT,MODEL,TRAN,SERIAL,PTTYPE,PARTTYPE,START,LOG-SEC,VENDOR,PARTLABEL");
        DiskInventory inventory;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                inventory = LsblkParser.Parse(json);
            }
            catch (Exception ex)
            {
                throw new DiskOperationException("lsblk returned data lethaldupe could not read. " + ex.Message, ex);
            }
        }
        else
        {
            inventory = SysfsDiskCatalog.List();
        }

        var procMounts = ReadProcMounts()
            .Select(mount => (Device: LinuxSystemDisks.FollowLinks(mount.Device, ReadLink), mount.Mount))
            .ToList();
        var protectedDisks = LinuxSystemDisks.ProtectedDisks(procMounts, Slaves);
        var used = ProcessText.TryRun("df", "-B1 -P");
        var usedMap = used == null ? new Dictionary<string, ulong>(StringComparer.Ordinal) : DfParser.ParseUsedBytes(used);
        var disks = inventory.Disks.Select(disk =>
        {
            var system = disk.IsSystemDisk || protectedDisks.Contains(disk.DevicePath) || protectedDisks.Contains(disk.Id);
            var partitions = disk.Partitions.Select(partition =>
            {
                ulong? bytes = partition.UsedBytes;
                if (partition.MountPoint != null && usedMap.TryGetValue(partition.MountPoint, out var fromMount))
                    bytes = fromMount;
                return partition with { UsedBytes = bytes };
            }).ToList();
            return disk with { IsSystemDisk = system, IsBootDisk = system, Partitions = partitions };
        }).ToList();
        var mounts = inventory.Mounts.ToList();
        foreach (var (device, mount) in procMounts)
        {
            var disk = LinuxDeviceNames.DiskPath(device);
            if (!mounts.Any(existing => existing.DiskId == disk && existing.MountPoint == mount))
                mounts.Add(new MountedVolume(disk, mount, device));
        }

        return new DiskInventory(disks, mounts, null);
    }

    private static List<(string Device, string Mount)> ReadProcMounts()
    {
        var mounts = new List<(string, string)>();
        if (!File.Exists("/proc/mounts"))
            return mounts;
        foreach (var raw in File.ReadAllLines("/proc/mounts"))
        {
            var parts = raw.Split(' ');
            if (parts.Length < 2 || !parts[0].StartsWith("/dev/", StringComparison.Ordinal))
                continue;
            mounts.Add((Unescape(parts[0]), Unescape(parts[1])));
        }

        return mounts;
    }

    private static string? ReadLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> Slaves(string name)
    {
        var dir = "/sys/class/block/" + name + "/slaves";
        if (!Directory.Exists(dir))
            yield break;
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            yield return Path.GetFileName(entry);
    }

    private static string Unescape(string value) => value.Replace("\\040", " ", StringComparison.Ordinal);
}

public static class SysfsDiskCatalog
{
    public static DiskInventory List()
    {
        var disks = new List<PhysicalDisk>();
        if (!Directory.Exists("/sys/block"))
            return new DiskInventory(disks, [], null);
        foreach (var dir in Directory.EnumerateDirectories("/sys/block"))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith("loop", StringComparison.Ordinal) || name.StartsWith("ram", StringComparison.Ordinal) || name.StartsWith("zram", StringComparison.Ordinal))
                continue;
            var sector = ReadInt(Path.Combine(dir, "queue", "logical_block_size"), 512);
            var sectors = ReadULong(Path.Combine(dir, "size"));
            var model = ReadText(Path.Combine(dir, "device", "model")) ?? name;
            var serial = ReadText(Path.Combine(dir, "device", "serial")) ?? "";
            var removable = ReadText(Path.Combine(dir, "removable")) == "1";
            var partitions = new List<DiskPartition>();
            foreach (var child in Directory.EnumerateDirectories(dir))
            {
                var partName = Path.GetFileName(child);
                if (!partName.StartsWith(name, StringComparison.Ordinal) || !File.Exists(Path.Combine(child, "start")))
                    continue;
                var start = ReadULong(Path.Combine(child, "start"));
                var length = ReadULong(Path.Combine(child, "size"));
                var number = 1;
                var digits = partName[name.Length..].TrimStart('p');
                if (int.TryParse(digits, out var parsed))
                    number = parsed;
                partitions.Add(new DiskPartition
                {
                    Number = number,
                    OffsetBytes = start * (ulong)sector,
                    LengthBytes = length * (ulong)sector,
                });
            }

            var path = "/dev/" + name;
            disks.Add(new PhysicalDisk
            {
                Id = path,
                DevicePath = path,
                Model = model.Trim(),
                Serial = serial.Trim(),
                SizeBytes = sectors * (ulong)sector,
                SectorSize = sector,
                Bus = name.StartsWith("nvme", StringComparison.Ordinal) ? "NVMe" : "Disk",
                IsRemovable = removable,
                IsSystemDisk = false,
                IsBootDisk = false,
                TableStyle = PartitionTableStyle.Unknown,
                Partitions = partitions.OrderBy(p => p.OffsetBytes).ToList(),
            });
        }

        return new DiskInventory(disks, [], null);
    }

    private static string? ReadText(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    private static int ReadInt(string path, int fallback) => int.TryParse(ReadText(path), out var value) && value > 0 ? value : fallback;
    private static ulong ReadULong(string path) => ulong.TryParse(ReadText(path), out var value) ? value : 0;
}

public static class MacOsDiskCatalog
{
    public static DiskInventory List()
    {
        var list = ProcessText.TryRun("diskutil", "list -plist");
        if (string.IsNullOrWhiteSpace(list))
            throw new DiskOperationException("diskutil list failed. lethaldupe needs diskutil to see disks on macOS.");
        var bootInfo = ProcessText.TryRun("diskutil", "info /") ?? "";
        var apfs = ProcessText.TryRun("diskutil", "apfs list");
        var boot = DiskutilText.BootDisk(bootInfo, apfs);
        var ids = new List<string>();
        if (Plist.Parse(list) is PlistValue.Dict root && root.Array("AllDisksAndPartitions") is { } array)
        {
            foreach (var disk in array.Items.OfType<PlistValue.Dict>())
            {
                var id = disk.String("DeviceIdentifier");
                if (!string.IsNullOrWhiteSpace(id))
                    ids.Add(id);
                if (disk.Array("Partitions") is { } parts)
                {
                    foreach (var part in parts.Items.OfType<PlistValue.Dict>())
                    {
                        var partId = part.String("DeviceIdentifier");
                        if (!string.IsNullOrWhiteSpace(partId))
                            ids.Add(partId);
                    }
                }
            }
        }

        var info = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in ids.Distinct())
        {
            var text = ProcessText.TryRun("diskutil", "info " + id);
            if (!string.IsNullOrWhiteSpace(text))
                info[id] = text;
        }

        return DiskutilListParser.Parse(list, info, boot);
    }
}

[SupportedOSPlatform("windows")]
public static partial class WindowsDiskCatalog
{
    public static DiskInventory List()
    {
        var system = SystemDrive();
        var letters = VolumeMap();
        var disks = new List<PhysicalDisk>();
        var mounts = new List<MountedVolume>();
        for (var number = 0; number < 16; number++)
        {
            var path = $@"\\.\PhysicalDrive{number}";
            Microsoft.Win32.SafeHandles.SafeFileHandle handle;
            try
            {
                handle = WindowsNative.OpenDevice(path, write: false);
            }
            catch (DiskOperationException)
            {
                continue;
            }

            using (handle)
            {
                var length = new byte[8];
                if (!WindowsNative.TryControl(handle, 0x0007405C, null, length, out var lengthBytes) || lengthBytes < 8)
                    continue;
                var size = (ulong)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(length);
                var sectorSize = 512;
                var geometry = new byte[32];
                if (WindowsNative.TryControl(handle, 0x00070000, null, geometry, out var geometryBytes) && geometryBytes >= 24)
                {
                    var reported = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(geometry.AsSpan(20));
                    if (reported is 512 or 1024 or 2048 or 4096)
                        sectorSize = (int)reported;
                }
                var query = new byte[12];
                var descriptor = new byte[1024];
                if (!WindowsNative.TryControl(handle, 0x002D1400, query, descriptor, out _))
                    descriptor.AsSpan().Clear();
                var described = StorageDescriptorParser.Parse(descriptor);
                var layout = new byte[48 + 144 * 128];
                var style = PartitionTableStyle.Unknown;
                var partitions = new List<DiskPartition>();
                if (WindowsNative.TryControl(handle, 0x00070050, null, layout, out var layoutBytes) && layoutBytes > 0)
                {
                    var parsed = WindowsDriveLayoutParser.Parse(layout.AsSpan(0, (int)Math.Min(layoutBytes, (uint)layout.Length)));
                    style = parsed.Style;
                    foreach (var part in parsed.Partitions)
                    {
                        var match = letters.FirstOrDefault(letter => letter.DiskNumber == (uint)number && letter.Offset == part.Offset);
                        partitions.Add(new DiskPartition
                        {
                            Number = part.Number,
                            OffsetBytes = part.Offset,
                            LengthBytes = part.Length,
                            Label = match?.Label ?? part.Name,
                            MountPoint = match?.Root,
                            FileSystem = match?.FileSystem ?? FsFromKind(part.Kind, part.MbrType),
                            UsedBytes = match?.Used,
                            Kind = part.Kind,
                            IsBoot = part.Boot,
                            IsSystem = match?.Root != null && string.Equals(TrimSlash(match.Root), TrimSlash(system), StringComparison.OrdinalIgnoreCase),
                        });
                        if (match?.Root != null)
                            mounts.Add(new MountedVolume($"PhysicalDrive{number}", match.Root, path));
                    }
                }

                var id = $"PhysicalDrive{number}";
                var systemDisk = string.Equals(id, letters.FirstOrDefault(letter => string.Equals(TrimSlash(letter.Root), TrimSlash(system), StringComparison.OrdinalIgnoreCase))?.DiskId, StringComparison.OrdinalIgnoreCase)
                    || partitions.Any(p => p.IsSystem);
                disks.Add(new PhysicalDisk
                {
                    Id = id,
                    DevicePath = path,
                    Model = described.Model,
                    Serial = described.Serial,
                    SizeBytes = size,
                    SectorSize = sectorSize,
                    Bus = described.Bus,
                    IsRemovable = described.Removable,
                    IsSystemDisk = systemDisk,
                    IsBootDisk = systemDisk,
                    TableStyle = style,
                    Partitions = partitions,
                });
            }
        }

        return new DiskInventory(disks, mounts, system);
    }

    private static string? SystemDrive()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var root = Path.GetPathRoot(windows);
        return string.IsNullOrWhiteSpace(root) ? null : root;
    }

    private static string? TrimSlash(string? value) => value?.TrimEnd('\\', '/');

    private static string? FsFromKind(PartitionKind kind, byte mbr) => kind switch
    {
        PartitionKind.EfiSystem => "FAT32",
        PartitionKind.MicrosoftBasicData when mbr == 0x07 => "NTFS",
        PartitionKind.LinuxFilesystem => "ext4",
        PartitionKind.AppleApfs => "APFS",
        _ => null,
    };

    private static List<LetterMap> VolumeMap()
    {
        var maps = new List<LetterMap>();
        var mask = GetLogicalDrives();
        for (var i = 0; i < 26; i++)
        {
            if ((mask & (1u << i)) == 0)
                continue;
            var letter = (char)('A' + i);
            var root = letter + ":\\";
            try
            {
                using var handle = WindowsNative.OpenDevice(@"\\.\" + letter + ":", write: false);
                var buffer = new byte[8 + 24 * 4];
                if (!WindowsNative.TryControl(handle, 0x00560000, null, buffer, out var returned) || returned < 32)
                    continue;
                var extents = VolumeExtentParser.Parse(buffer.AsSpan(0, (int)returned));
                if (extents.Count == 0)
                    continue;
                var extent = extents[0];
                var name = new char[261];
                var fs = new char[32];
                GetVolumeInformationW(root, name, name.Length, out _, out _, out _, fs, fs.Length);
                ulong free = 0, total = 0, totalFree = 0;
                ulong? used = null;
                if (GetDiskFreeSpaceExW(root, out free, out total, out totalFree) && total >= free)
                    used = total - free;
                maps.Add(new LetterMap($"PhysicalDrive{extent.DiskNumber}", extent.DiskNumber, extent.Offset, root, new string(name).TrimEnd('\0'), new string(fs).TrimEnd('\0'), used));
            }
            catch
            {
                // A drive letter can disappear while we are enumerating.
            }
        }

        return maps;
    }

    private sealed record LetterMap(string DiskId, uint DiskNumber, ulong Offset, string Root, string? Label, string? FileSystem, ulong? Used);

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    private static partial uint GetLogicalDrives();

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(string root, char[] name, int nameSize, out uint serial, out uint maxComponent, out uint flags, char[] fileSystem, int fileSystemSize);

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(string directory, out ulong free, out ulong total, out ulong totalFree);
}

internal static class ProcessText
{
    public static string? TryRun(string file, string arguments)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(file, arguments)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            using var process = System.Diagnostics.Process.Start(start);
            if (process == null)
                return null;
            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(20000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return null;
            }

            return process.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }
}
