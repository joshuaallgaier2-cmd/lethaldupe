using System.Text.Json;
using System.Text.RegularExpressions;

namespace LethalDupe.Platform;

public static class LinuxDeviceNames
{
    public static string DiskPath(string devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
            return "";
        var path = devicePath.Trim();
        if (!path.StartsWith("/dev/", StringComparison.Ordinal))
            path = "/dev/" + path.TrimStart('/');
        var name = path["/dev/".Length..];
        if (name.StartsWith("nvme", StringComparison.Ordinal)
            || name.StartsWith("mmcblk", StringComparison.Ordinal)
            || name.StartsWith("loop", StringComparison.Ordinal)
            || name.StartsWith("nbd", StringComparison.Ordinal))
        {
            var split = name.LastIndexOf('p');
            if (split > 0 && split < name.Length - 1 && name[(split + 1)..].All(char.IsDigit))
                name = name[..split];
        }
        else
        {
            var index = name.Length;
            while (index > 0 && char.IsDigit(name[index - 1]))
                index--;
            if (index > 0 && index < name.Length)
                name = name[..index];
        }

        return "/dev/" + name;
    }
}

public static class LinuxSystemDisks
{
    public static string FollowLinks(string device, Func<string, string?> readLink)
    {
        var current = device;
        for (var hop = 0; hop < 4; hop++)
        {
            var link = readLink(current);
            if (string.IsNullOrWhiteSpace(link))
                return current;
            current = link.StartsWith('/')
                ? link
                : ResolveRelative(current, link);
        }

        return current;
    }

    // Linux paths are always '/'-separated; do not use System.IO.Path here or the result
    // changes with the host OS (on Windows it produced "D:\dev\dm-0").
    private static string ResolveRelative(string current, string link)
    {
        var parts = new List<string>(current.Split('/', StringSplitOptions.RemoveEmptyEntries));
        if (parts.Count > 0)
            parts.RemoveAt(parts.Count - 1);
        foreach (var segment in link.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
                continue;
            }

            parts.Add(segment);
        }

        return "/" + string.Join('/', parts);
    }

    public static IReadOnlyList<string> ResolvePhysical(string device, Func<string, IEnumerable<string>> slaves)
    {
        var found = new List<string>();
        Walk(device, slaves, found, 0);
        return found;
    }

    public static HashSet<string> ProtectedDisks(
        IEnumerable<(string Device, string Mount)> mounts,
        Func<string, IEnumerable<string>> slaves,
        string? systemDrive = null)
    {
        var disks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (device, mount) in mounts)
        {
            if (!MountRules.IsProtected(mount, systemDrive))
                continue;
            foreach (var disk in ResolvePhysical(device, slaves))
                disks.Add(disk);
        }

        return disks;
    }

    private static void Walk(string device, Func<string, IEnumerable<string>> slaves, List<string> found, int depth)
    {
        if (depth > 8 || string.IsNullOrWhiteSpace(device))
            return;
        var name = Path.GetFileName(device);
        var children = slaves(name).Where(child => !string.IsNullOrWhiteSpace(child)).ToList();
        if (children.Count == 0)
        {
            var disk = LinuxDeviceNames.DiskPath(device);
            if (disk.Length > 0)
                found.Add(disk);
            return;
        }

        foreach (var child in children)
            Walk("/dev/" + child, slaves, found, depth + 1);
    }
}

public static class DfParser
{
    public static Dictionary<string, ulong> ParseUsedBytes(string text)
    {
        var used = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("Filesystem", StringComparison.OrdinalIgnoreCase))
                continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 6 || !ulong.TryParse(parts[2], out var bytes))
                continue;
            var mount = string.Join(' ', parts.Skip(5));
            used[mount] = bytes;
            used[parts[0]] = bytes;
        }

        return used;
    }
}

public static class LsblkParser
{
    public static DiskInventory Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var disks = new List<PhysicalDisk>();
        var mounts = new List<MountedVolume>();
        if (!document.RootElement.TryGetProperty("blockdevices", out var devices))
            return new DiskInventory(disks, mounts, null);

        foreach (var device in devices.EnumerateArray())
        {
            if (!string.Equals(StringOf(device, "type"), "disk", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = StringOf(device, "name") ?? "";
            if (name.StartsWith("loop", StringComparison.Ordinal) || name.StartsWith("zram", StringComparison.Ordinal) || name.StartsWith("ram", StringComparison.Ordinal))
                continue;
            var path = StringOf(device, "path") ?? "/dev/" + name;
            var sector = Positive(IntOf(device, "log-sec"), 512);
            var size = ULongOf(device, "size");
            var model = Join(StringOf(device, "vendor"), StringOf(device, "model")) ?? name;
            var bus = BusOf(StringOf(device, "tran"), name);
            var style = StyleOf(StringOf(device, "pttype"));
            var partitions = new List<DiskPartition>();
            if (device.TryGetProperty("children", out var children))
            {
                ulong cursor = 1024 * 1024;
                foreach (var child in children.EnumerateArray())
                {
                    if (!string.Equals(StringOf(child, "type"), "part", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var childName = StringOf(child, "name") ?? "";
                    var childPath = StringOf(child, "path") ?? "/dev/" + childName;
                    var length = ULongOf(child, "size");
                    var startSectors = ULongOf(child, "start");
                    var offset = startSectors > 0 ? startSectors * (ulong)sector : cursor;
                    var fs = StringOf(child, "fstype");
                    var label = StringOf(child, "label") ?? StringOf(child, "partlabel");
                    var mount = MountOf(child);
                    var number = PartitionNumber(childName);
                    var kind = KindOf(StringOf(child, "parttype"), fs, label, mount);
                    partitions.Add(new DiskPartition
                    {
                        Number = number,
                        OffsetBytes = offset,
                        LengthBytes = length,
                        Label = label,
                        MountPoint = mount,
                        FileSystem = DisplayFs(fs),
                        Kind = kind,
                        IsBoot = kind == PartitionKind.EfiSystem || string.Equals(mount, "/boot", StringComparison.Ordinal),
                        IsSystem = string.Equals(mount, "/", StringComparison.Ordinal),
                    });
                    if (!string.IsNullOrWhiteSpace(mount))
                        mounts.Add(new MountedVolume(path, mount!, childPath));
                    cursor = offset + length;
                }
            }

            var system = partitions.Any(p => MountRules.IsProtected(p.MountPoint, null));
            disks.Add(new PhysicalDisk
            {
                Id = path,
                DevicePath = path,
                Model = model,
                Serial = (StringOf(device, "serial") ?? "").Trim(),
                SizeBytes = size,
                SectorSize = sector,
                Bus = bus,
                IsRemovable = string.Equals(StringOf(device, "tran"), "usb", StringComparison.OrdinalIgnoreCase),
                IsSystemDisk = system,
                IsBootDisk = system,
                TableStyle = style,
                Partitions = partitions,
            });
        }

        return new DiskInventory(disks, mounts, null);
    }

    private static PartitionKind KindOf(string? partType, string? fs, string? label, string? mount)
    {
        if (Guid.TryParse(partType, out var guid))
        {
            var kind = PartitionTypes.KindFromTypeGuid(guid);
            if (kind != PartitionKind.Unknown)
                return kind;
        }

        if (string.Equals(mount, "/boot/efi", StringComparison.Ordinal) || (label?.Contains("EFI", StringComparison.OrdinalIgnoreCase) ?? false))
            return PartitionKind.EfiSystem;
        if (fs is not null && fs.StartsWith("ext", StringComparison.OrdinalIgnoreCase) || fs is "xfs" or "btrfs")
            return PartitionKind.LinuxFilesystem;
        if (string.Equals(fs, "ntfs", StringComparison.OrdinalIgnoreCase))
            return PartitionKind.MicrosoftBasicData;
        if (string.Equals(fs, "apfs", StringComparison.OrdinalIgnoreCase))
            return PartitionKind.AppleApfs;
        return PartitionKind.Unknown;
    }

    private static string? DisplayFs(string? fs) => fs?.ToLowerInvariant() switch
    {
        "vfat" => "FAT32",
        "ntfs" => "NTFS",
        "ext4" => "ext4",
        "exfat" => "exFAT",
        null or "" => null,
        _ => fs,
    };

    private static int PartitionNumber(string name)
    {
        var index = name.Length;
        while (index > 0 && char.IsDigit(name[index - 1]))
            index--;
        return int.TryParse(name[index..], out var number) ? number : 1;
    }

    private static string BusOf(string? transport, string name)
    {
        if (!string.IsNullOrWhiteSpace(transport))
        {
            return transport.ToLowerInvariant() switch
            {
                "nvme" => "NVMe",
                "sata" => "SATA",
                "usb" => "USB",
                "sas" => "SAS",
                "virtio" => "VirtIO",
                "ata" => "ATA",
                _ => transport.ToUpperInvariant(),
            };
        }

        if (name.StartsWith("nvme", StringComparison.Ordinal)) return "NVMe";
        if (name.StartsWith("vd", StringComparison.Ordinal)) return "VirtIO";
        if (name.StartsWith("mmcblk", StringComparison.Ordinal)) return "MMC";
        return "Disk";
    }

    private static PartitionTableStyle StyleOf(string? value) => value?.ToLowerInvariant() switch
    {
        "gpt" => PartitionTableStyle.Gpt,
        "dos" or "mbr" => PartitionTableStyle.Mbr,
        _ => PartitionTableStyle.Unknown,
    };

    private static string? MountOf(JsonElement element)
    {
        if (element.TryGetProperty("mountpoints", out var many) && many.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in many.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    return item.GetString();
            }
        }

        return StringOf(element, "mountpoint");
    }

    private static string? StringOf(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static ulong ULongOf(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String && ulong.TryParse(value.GetString(), out var parsed))
            return parsed;
        return 0;
    }

    private static int IntOf(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
            return parsed;
        return 0;
    }

    private static int Positive(int value, int fallback) => value > 0 ? value : fallback;

    private static string? Join(string? vendor, string? model)
    {
        var text = $"{vendor} {model}".Trim();
        return text.Length == 0 ? null : Regex.Replace(text, @"\s+", " ");
    }
}

public sealed record DiskInventory(IReadOnlyList<PhysicalDisk> Disks, IReadOnlyList<MountedVolume> Mounts, string? SystemDrive);
