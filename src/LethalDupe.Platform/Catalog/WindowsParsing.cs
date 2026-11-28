using System.Buffers.Binary;
using System.Text;

namespace LethalDupe.Platform;

public static class WindowsDriveLayoutParser
{
    public const int HeaderBytes = 48;
    public const int EntryBytes = 144;

    public readonly record struct ParsedPartition(
        int Number,
        ulong Offset,
        ulong Length,
        bool Boot,
        PartitionKind Kind,
        string? Name,
        byte MbrType);

    public static (PartitionTableStyle Style, IReadOnlyList<ParsedPartition> Partitions) Parse(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < HeaderBytes)
            return (PartitionTableStyle.Unknown, []);
        var styleCode = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        var count = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(4));
        var style = styleCode switch
        {
            0 => PartitionTableStyle.Mbr,
            1 => PartitionTableStyle.Gpt,
            _ => PartitionTableStyle.Unknown,
        };
        var partitions = new List<ParsedPartition>();
        if (count < 0 || count > 256)
            return (style, partitions);
        for (var i = 0; i < count; i++)
        {
            var start = HeaderBytes + i * EntryBytes;
            if (start + 32 > buffer.Length)
                break;
            var entry = buffer[start..];
            var offset = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(8));
            var length = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(16));
            var number = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(24));
            if (length <= 0 || offset < 0)
                continue;
            var boot = false;
            var kind = PartitionKind.Unknown;
            string? name = null;
            byte mbrType = 0;
            if (style == PartitionTableStyle.Mbr && entry.Length >= 36)
            {
                mbrType = entry[32];
                boot = entry[33] != 0;
                kind = mbrType switch
                {
                    0xEF => PartitionKind.EfiSystem,
                    0x07 => PartitionKind.MicrosoftBasicData,
                    0x83 => PartitionKind.LinuxFilesystem,
                    0xAF => PartitionKind.AppleApfs,
                    _ => PartitionKind.Unknown,
                };
            }
            else if (style == PartitionTableStyle.Gpt && entry.Length >= 144)
            {
                var type = new Guid(entry.Slice(32, 16));
                kind = PartitionTypes.KindFromTypeGuid(type);
                name = Encoding.Unicode.GetString(entry.Slice(72, 72)).TrimEnd('\0', ' ');
                if (name.Length == 0)
                    name = null;
            }

            partitions.Add(new ParsedPartition(number, (ulong)offset, (ulong)length, boot, kind, name, mbrType));
        }

        return (style, partitions);
    }
}

public static class VolumeExtentParser
{
    public readonly record struct VolumeDiskExtent(uint DiskNumber, ulong Offset, ulong Length);

    public static IReadOnlyList<VolumeDiskExtent> Parse(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < 8)
            return [];
        var count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        var extents = new List<VolumeDiskExtent>();
        for (var i = 0; i < count && i < 32; i++)
        {
            var start = 8 + i * 24;
            if (start + 24 > buffer.Length)
                break;
            var disk = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(start));
            var offset = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(start + 8));
            var length = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(start + 16));
            extents.Add(new VolumeDiskExtent(disk, offset < 0 ? 0 : (ulong)offset, length < 0 ? 0 : (ulong)length));
        }

        return extents;
    }
}

public static class StorageDescriptorParser
{
    public static (string Model, string Serial, bool Removable, string Bus) Parse(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < 32)
            return ("Disk", "", false, "Disk");
        var removable = buffer[10] != 0;
        var vendor = CString(buffer, BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(12)));
        var product = CString(buffer, BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(16)));
        var serial = CString(buffer, BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(24)));
        var bus = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(28));
        var model = $"{vendor} {product}".Trim();
        return (model.Length == 0 ? "Disk" : model, serial.Trim(), removable, BusName(bus));
    }

    public static string BusName(uint bus) => bus switch
    {
        1 => "SCSI",
        3 => "ATA",
        7 => "USB",
        8 => "RAID",
        10 => "SAS",
        11 => "SATA",
        14 => "Virtual",
        17 => "NVMe",
        _ => "Disk",
    };

    private static string CString(ReadOnlySpan<byte> buffer, int offset)
    {
        if (offset <= 0 || offset >= buffer.Length)
            return "";
        var end = offset;
        while (end < buffer.Length && buffer[end] != 0)
            end++;
        return Encoding.ASCII.GetString(buffer[offset..end]).Trim();
    }
}
