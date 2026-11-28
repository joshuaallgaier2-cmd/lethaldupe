using System.Buffers.Binary;
using System.Text;

namespace LethalDupe.Core;

public static class Crc32Util
{
    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var hash = System.IO.Hashing.Crc32.Hash(data);
        return BinaryPrimitives.ReadUInt32LittleEndian(hash);
    }
}

public static class PartitionTypes
{
    public static readonly Guid EfiSystem = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");
    public static readonly Guid MicrosoftBasicData = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
    public static readonly Guid MicrosoftReserved = new("E3C9E316-0B5C-4DB8-817D-F92DF00215AE");
    public static readonly Guid LinuxFilesystem = new("0FC63DAF-8483-4772-8E79-3D69D8477DE4");
    public static readonly Guid AppleApfs = new("7C3457EF-0000-11AA-AA11-00306543ECAC");
    public static readonly Guid Recovery = new("DE94BBA4-06D1-4D40-A16A-BFD50179D6AC");

    public static Guid GuidFor(PartitionKind kind, string? fileSystem)
    {
        if (kind == PartitionKind.EfiSystem)
            return EfiSystem;
        if (kind == PartitionKind.MicrosoftReserved)
            return MicrosoftReserved;
        if (kind == PartitionKind.Recovery)
            return Recovery;
        if (kind == PartitionKind.AppleApfs || Is(fileSystem, "APFS", "HFS+", "HFS"))
            return AppleApfs;
        if (kind == PartitionKind.LinuxFilesystem || Is(fileSystem, "ext4", "ext3", "ext2", "xfs", "btrfs", "f2fs"))
            return LinuxFilesystem;
        return MicrosoftBasicData;
    }

    public static PartitionKind KindFromTypeGuid(Guid type)
    {
        if (type == EfiSystem) return PartitionKind.EfiSystem;
        if (type == MicrosoftReserved) return PartitionKind.MicrosoftReserved;
        if (type == LinuxFilesystem) return PartitionKind.LinuxFilesystem;
        if (type == AppleApfs) return PartitionKind.AppleApfs;
        if (type == Recovery) return PartitionKind.Recovery;
        if (type == MicrosoftBasicData) return PartitionKind.MicrosoftBasicData;
        return PartitionKind.Unknown;
    }

    public static byte MbrCode(PartitionKind kind, string? fileSystem)
    {
        if (kind == PartitionKind.EfiSystem)
            return 0xEF;
        if (Is(fileSystem, "FAT32"))
            return 0x0C;
        if (Is(fileSystem, "FAT16"))
            return 0x0E;
        if (Is(fileSystem, "ext4", "ext3", "ext2", "xfs", "btrfs"))
            return 0x83;
        if (Is(fileSystem, "APFS", "HFS+", "HFS") || kind == PartitionKind.AppleApfs)
            return 0xAF;
        return 0x07;
    }

    private static bool Is(string? value, params string[] options) =>
        options.Any(option => string.Equals(value, option, StringComparison.OrdinalIgnoreCase));
}

public sealed record GptImage(
    byte[] Primary,
    byte[] BackupEntries,
    byte[] BackupHeader,
    ulong BackupEntriesOffset,
    ulong BackupHeaderOffset,
    Guid DiskId);

public static class GptTable
{
    public const int EntryCount = 128;
    public const int EntrySize = 128;
    public const int EntryBytes = EntryCount * EntrySize;

    public static GptImage Build(DiskGeometry geometry, IReadOnlyList<PlannedPartition> partitions, Guid? diskId = null)
    {
        if (geometry.Style != PartitionTableStyle.Gpt)
            throw new DiskOperationException("GPT writer was given a non-GPT geometry.");
        var sectorSize = geometry.SectorSize;
        var id = diskId ?? Guid.NewGuid();
        var entries = new byte[EntryBytes];
        for (var i = 0; i < partitions.Count && i < EntryCount; i++)
        {
            WriteEntry(entries.AsSpan(i * EntrySize, EntrySize), partitions[i], sectorSize);
        }

        var entriesCrc = Crc32Util.Compute(entries);
        var diskSectors = geometry.DiskSize / (ulong)sectorSize;
        var backupHeaderLba = diskSectors - 1;
        var backupEntriesLba = backupHeaderLba - (ulong)geometry.EntrySectors;
        var firstUsableLba = geometry.FirstUsableByte / (ulong)sectorSize;
        var lastUsableLba = geometry.LastUsableExclusive / (ulong)sectorSize - 1;

        var primarySectors = 2 + geometry.EntrySectors;
        var primary = new byte[primarySectors * sectorSize];
        WriteProtectiveMbr(primary.AsSpan(0, sectorSize), diskSectors);
        WriteHeader(
            primary.AsSpan(sectorSize, sectorSize),
            currentLba: 1,
            backupLba: backupHeaderLba,
            firstUsableLba,
            lastUsableLba,
            id,
            entriesLba: 2,
            entriesCrc);
        entries.CopyTo(primary.AsSpan(2 * sectorSize));

        var backupHeader = new byte[sectorSize];
        WriteHeader(
            backupHeader,
            backupHeaderLba,
            backupLba: 1,
            firstUsableLba,
            lastUsableLba,
            id,
            backupEntriesLba,
            entriesCrc);

        return new GptImage(
            primary,
            entries,
            backupHeader,
            backupEntriesLba * (ulong)sectorSize,
            backupHeaderLba * (ulong)sectorSize,
            id);
    }

    private static void WriteEntry(Span<byte> entry, PlannedPartition partition, int sectorSize)
    {
        PartitionTypes.GuidFor(partition.Kind, partition.FileSystem).TryWriteBytes(entry[..16]);
        Guid.NewGuid().TryWriteBytes(entry.Slice(16, 16));
        var firstLba = partition.DestOffset / (ulong)sectorSize;
        var lastLba = (partition.DestOffset + partition.DestLength) / (ulong)sectorSize - 1;
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(32), firstLba);
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(40), lastLba);
        var attributes = partition.Kind == PartitionKind.EfiSystem ? 1UL : 0UL;
        BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(48), attributes);
        var name = partition.Label ?? partition.FileSystem ?? "Partition";
        Encoding.Unicode.GetBytes(name.AsSpan(0, Math.Min(name.Length, 36)), entry.Slice(56, 72));
    }

    private static void WriteHeader(
        Span<byte> sector,
        ulong currentLba,
        ulong backupLba,
        ulong firstUsableLba,
        ulong lastUsableLba,
        Guid diskId,
        ulong entriesLba,
        uint entriesCrc)
    {
        sector.Clear();
        "EFI PART"u8.CopyTo(sector);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(8), 0x00010000);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(12), 92);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(24), currentLba);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(32), backupLba);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(40), firstUsableLba);
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(48), lastUsableLba);
        diskId.TryWriteBytes(sector.Slice(56, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(sector.Slice(72), entriesLba);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(80), EntryCount);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(84), EntrySize);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(88), entriesCrc);
        var crc = Crc32Util.Compute(sector[..92]);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.Slice(16), crc);
    }

    private static void WriteProtectiveMbr(Span<byte> sector, ulong diskSectors)
    {
        sector.Clear();
        var entry = sector.Slice(446, 16);
        entry[4] = 0xEE;
        BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(8), 1);
        var size = diskSectors > 0xFFFFFFFF ? 0xFFFFFFFF : (uint)(diskSectors - 1);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(12), size);
        entry[1] = 0x00;
        entry[2] = 0x02;
        entry[3] = 0x00;
        entry[5] = 0xFF;
        entry[6] = 0xFF;
        entry[7] = 0xFF;
        sector[510] = 0x55;
        sector[511] = 0xAA;
    }
}

public static class MbrTable
{
    public static byte[] Build(DiskGeometry geometry, IReadOnlyList<PlannedPartition> partitions)
    {
        if (partitions.Count > 4)
            throw new DiskOperationException("MBR supports at most four primary partitions.");
        var sector = new byte[geometry.SectorSize];
        Random.Shared.NextBytes(sector.AsSpan(440, 4));
        for (var i = 0; i < partitions.Count; i++)
        {
            var partition = partitions[i];
            var entry = sector.AsSpan(446 + i * 16, 16);
            entry[0] = partition.IsBoot ? (byte)0x80 : (byte)0x00;
            entry[1] = 0xFE;
            entry[2] = 0xFF;
            entry[3] = 0xFF;
            entry[4] = PartitionTypes.MbrCode(partition.Kind, partition.FileSystem);
            entry[5] = 0xFE;
            entry[6] = 0xFF;
            entry[7] = 0xFF;
            var start = partition.DestOffset / (ulong)geometry.SectorSize;
            var count = partition.DestLength / (ulong)geometry.SectorSize;
            if (start > uint.MaxValue || count > uint.MaxValue)
                throw new DiskOperationException("A partition does not fit in an MBR.");
            BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(8), (uint)start);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(12), (uint)count);
        }

        sector[510] = 0x55;
        sector[511] = 0xAA;
        return sector;
    }
}
