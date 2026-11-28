using System.Xml.Linq;

namespace LethalDupe.Platform;

public abstract record PlistValue
{
    public sealed record Dict(Dictionary<string, PlistValue> Items) : PlistValue
    {
        public PlistValue? Get(string key) => Items.TryGetValue(key, out var value) ? value : null;
        public string? String(string key) => Get(key) is Str text ? text.Value : null;
        public long? Integer(string key) => Get(key) is Int number ? number.Value : null;
        public Arr? Array(string key) => Get(key) as Arr;
    }

    public sealed record Arr(List<PlistValue> Items) : PlistValue;
    public sealed record Str(string Value) : PlistValue;
    public sealed record Int(long Value) : PlistValue;
    public sealed record Bool(bool Value) : PlistValue;
    public sealed record Other : PlistValue;
}

public static class Plist
{
    public static PlistValue Parse(string xml)
    {
        var settings = new System.Xml.XmlReaderSettings
        {
            DtdProcessing = System.Xml.DtdProcessing.Ignore,
            XmlResolver = null,
        };
        using var reader = System.Xml.XmlReader.Create(new StringReader(xml), settings);
        var document = XDocument.Load(reader);
        var root = document.Root?.Element("dict") ?? document.Root;
        if (root == null)
            throw new DiskOperationException("The plist is empty.");
        return Read(root);
    }

    private static PlistValue Read(XElement element) => element.Name.LocalName switch
    {
        "dict" => new PlistValue.Dict(ReadDict(element)),
        "array" => new PlistValue.Arr(element.Elements().Select(Read).ToList()),
        "string" => new PlistValue.Str(element.Value),
        "integer" => new PlistValue.Int(long.TryParse(element.Value, out var number) ? number : 0),
        "true" => new PlistValue.Bool(true),
        "false" => new PlistValue.Bool(false),
        _ => new PlistValue.Other(),
    };

    private static Dictionary<string, PlistValue> ReadDict(XElement element)
    {
        var items = new Dictionary<string, PlistValue>(StringComparer.Ordinal);
        string? key = null;
        foreach (var child in element.Elements())
        {
            if (child.Name.LocalName == "key")
            {
                key = child.Value;
                continue;
            }

            if (key != null)
            {
                items[key] = Read(child);
                key = null;
            }
        }

        return items;
    }
}

public static class DiskutilText
{
    public static Dictionary<string, string> Fields(string text)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (!fields.ContainsKey(key))
                fields[key] = value;
        }

        return fields;
    }

    public static ulong? Bytes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var paren = System.Text.RegularExpressions.Regex.Match(value, @"\((\d+)\s+Bytes\)");
        if (paren.Success && ulong.TryParse(paren.Groups[1].Value, out var fromParen))
            return fromParen;
        var leading = System.Text.RegularExpressions.Regex.Match(value, @"^(\d+)\s+Bytes");
        if (leading.Success && ulong.TryParse(leading.Groups[1].Value, out var fromLeading))
            return fromLeading;
        return null;
    }

    public static string WholeDisk(string identifier)
    {
        var match = System.Text.RegularExpressions.Regex.Match(identifier.Trim(), @"^(disk\d+)");
        return match.Success ? match.Groups[1].Value : identifier.Trim();
    }

    public static string? BootDisk(string volumeInfo, string? apfsList = null)
    {
        var fields = Fields(volumeInfo);
        if (fields.TryGetValue("APFS Physical Store", out var store))
            return WholeDisk(store.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]);
        var container = fields.TryGetValue("Part of Whole", out var parent) ? WholeDisk(parent) : null;
        if (!string.IsNullOrWhiteSpace(apfsList))
        {
            var map = PhysicalStores(apfsList);
            if (container != null && map.TryGetValue(container, out var fromContainer))
                return fromContainer;
            if (map.Count == 1)
                return map.Values.First();
        }

        return container;
    }

    public static Dictionary<string, string> PhysicalStores(string apfsList)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string? container = null;
        foreach (var raw in apfsList.Split('\n'))
        {
            var containerMatch = System.Text.RegularExpressions.Regex.Match(raw, @"Container\s+(disk\d+)");
            if (containerMatch.Success)
                container = containerMatch.Groups[1].Value;
            var store = System.Text.RegularExpressions.Regex.Match(raw, @"Physical Store\s+(disk\d+s\d+)");
            if (store.Success && container != null)
                map[container] = WholeDisk(store.Groups[1].Value);
        }

        return map;
    }
}

public static class DiskutilListParser
{
    public static DiskInventory Parse(string listPlist, IReadOnlyDictionary<string, string> infoText, string? bootDiskId)
    {
        if (Plist.Parse(listPlist) is not PlistValue.Dict root)
            throw new DiskOperationException("diskutil list did not return a plist dictionary.");
        var array = root.Array("AllDisksAndPartitions") ?? new PlistValue.Arr([]);
        var disks = new List<PhysicalDisk>();
        var mounts = new List<MountedVolume>();
        foreach (var item in array.Items.OfType<PlistValue.Dict>())
        {
            var id = item.String("DeviceIdentifier");
            var content = item.String("Content") ?? "";
            if (string.IsNullOrWhiteSpace(id) || !content.Contains("partition_scheme", StringComparison.OrdinalIgnoreCase))
                continue;
            var diskInfo = Info(infoText, id);
            var sector = (int)(DiskutilText.Bytes(Value(diskInfo, "Device Block Size")) ?? 512);
            var size = DiskutilText.Bytes(Value(diskInfo, "Disk Size")) ?? (ulong)(item.Integer("Size") ?? 0);
            var partitions = new List<DiskPartition>();
            var cursor = 1024UL * 1024;
            var partArray = item.Array("Partitions");
            if (partArray != null)
            {
                var number = 1;
                foreach (var part in partArray.Items.OfType<PlistValue.Dict>())
                {
                    var partId = part.String("DeviceIdentifier") ?? $"{id}s{number}";
                    var partInfo = Info(infoText, partId);
                    var partContent = Value(partInfo, "Partition Type") ?? part.String("Content") ?? "";
                    var length = DiskutilText.Bytes(Value(partInfo, "Disk Size")) ?? (ulong)(part.Integer("Size") ?? 0);
                    var offset = DiskutilText.Bytes(Value(partInfo, "Partition Offset")) ?? cursor;
                    var fs = Value(partInfo, "Name (User Visible)") ?? Value(partInfo, "File System Personality");
                    var label = Value(partInfo, "Volume Name");
                    if (label?.Contains("Not applicable", StringComparison.OrdinalIgnoreCase) == true)
                        label = null;
                    var mount = Value(partInfo, "Mount Point");
                    if (mount?.Contains("Not applicable", StringComparison.OrdinalIgnoreCase) == true)
                        mount = null;
                    var used = DiskutilText.Bytes(Value(partInfo, "Volume Used Space"));
                    var kind = KindOf(partContent, fs);
                    partitions.Add(new DiskPartition
                    {
                        Number = number,
                        OffsetBytes = offset,
                        LengthBytes = length,
                        Label = label ?? Friendly(partContent),
                        MountPoint = mount,
                        FileSystem = fs ?? Friendly(partContent),
                        UsedBytes = used,
                        Kind = kind,
                        IsBoot = kind == PartitionKind.EfiSystem,
                    });
                    if (!string.IsNullOrWhiteSpace(mount))
                        mounts.Add(new MountedVolume(id, mount!, "/dev/" + partId));
                    cursor = offset + length;
                    number++;
                }
            }

            var system = string.Equals(id, bootDiskId, StringComparison.OrdinalIgnoreCase)
                || partitions.Any(p => MountRules.IsProtected(p.MountPoint, null));
            var removable = IsYes(Value(diskInfo, "Removable Media")) || IsYes(Value(diskInfo, "Ejectable"));
            disks.Add(new PhysicalDisk
            {
                Id = id,
                DevicePath = "/dev/r" + id,
                Model = Clean(Value(diskInfo, "Device / Media Name")) ?? id,
                Serial = "",
                SizeBytes = size,
                SectorSize = sector,
                Bus = Value(diskInfo, "Protocol") ?? "Disk",
                IsRemovable = removable,
                IsSystemDisk = system,
                IsBootDisk = system,
                TableStyle = content.Contains("GUID", StringComparison.OrdinalIgnoreCase) ? PartitionTableStyle.Gpt
                    : content.Contains("FDisk", StringComparison.OrdinalIgnoreCase) ? PartitionTableStyle.Mbr
                    : PartitionTableStyle.Unknown,
                Partitions = partitions,
            });
        }

        return new DiskInventory(disks, mounts, null);
    }

    private static Dictionary<string, string> Info(IReadOnlyDictionary<string, string> infoText, string id) =>
        infoText.TryGetValue(id, out var text) ? DiskutilText.Fields(text) : [];

    private static string? Value(Dictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out var value) ? value : null;

    private static bool IsYes(string? value) =>
        value != null && (value.Contains("Removable", StringComparison.OrdinalIgnoreCase) || value.Equals("Yes", StringComparison.OrdinalIgnoreCase));

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Contains("Not applicable", StringComparison.OrdinalIgnoreCase) ? null : value;

    private static string? Friendly(string content) => content switch
    {
        "EFI" => "EFI",
        "Apple_APFS" => "APFS",
        "Apple_HFS" => "HFS+",
        "" => null,
        _ => content.Replace('_', ' '),
    };

    private static PartitionKind KindOf(string content, string? fs)
    {
        if (content.Contains("EFI", StringComparison.OrdinalIgnoreCase))
            return PartitionKind.EfiSystem;
        if (content.Contains("APFS", StringComparison.OrdinalIgnoreCase) || string.Equals(fs, "APFS", StringComparison.OrdinalIgnoreCase))
            return PartitionKind.AppleApfs;
        if (content.Contains("HFS", StringComparison.OrdinalIgnoreCase))
            return PartitionKind.AppleApfs;
        if (content.Contains("Microsoft Basic Data", StringComparison.OrdinalIgnoreCase))
            return PartitionKind.MicrosoftBasicData;
        return PartitionKind.Unknown;
    }
}
