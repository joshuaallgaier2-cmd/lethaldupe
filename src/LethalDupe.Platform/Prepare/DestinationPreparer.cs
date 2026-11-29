using System.Diagnostics;
using System.Runtime.Versioning;

namespace LethalDupe.Platform;

public static class DestinationPreparer
{
    public static void Prepare(PhysicalDisk disk, IReadOnlyList<MountedVolume> mounts, string? systemDrive, IOperationLog log)
    {
        if (disk.IsSystemDisk || disk.IsBootDisk || MountRules.DiskHostsProtectedMount(disk.Id, mounts, systemDrive))
        {
            throw new SafetyException(new SafetyReport([
                new SafetyIssue(SafetyCode.DestinationIsSystemDisk, $"{disk.Id} is the system or boot disk. lethaldupe will not erase it.")
            ]));
        }

        if (OperatingSystem.IsWindows())
            PrepareWindows(disk, log);
        else if (OperatingSystem.IsLinux())
            PrepareLinux(disk, mounts, log);
        else if (OperatingSystem.IsMacOS())
            PrepareMac(disk, log);
    }

    [SupportedOSPlatform("windows")]
    private static void PrepareWindows(PhysicalDisk disk, IOperationLog log)
    {
        foreach (var partition in disk.Partitions)
        {
            var root = partition.MountPoint;
            if (string.IsNullOrWhiteSpace(root) || root.Length < 2 || root[1] != ':')
                continue;
            var path = @"\\.\" + char.ToUpperInvariant(root[0]) + ":";
            log.Info($"Locking and dismounting {root.TrimEnd('\\')}.");
            using var handle = WindowsNative.OpenDevice(path, write: true);
            var unused = new byte[1];
            if (!WindowsNative.TryControl(handle, 0x00090018, null, unused, out _))
                throw new DiskOperationException($"Could not lock {root}. Close programs using that drive and try again.");
            if (!WindowsNative.TryControl(handle, 0x00090020, null, unused, out _))
                throw new DiskOperationException($"Could not dismount {root}.");
        }
    }

    private static void PrepareLinux(PhysicalDisk disk, IReadOnlyList<MountedVolume> mounts, IOperationLog log)
    {
        foreach (var mount in mounts.Where(m => string.Equals(m.DiskId, disk.Id, StringComparison.Ordinal) || string.Equals(m.DiskId, disk.DevicePath, StringComparison.Ordinal)))
        {
            if (string.IsNullOrWhiteSpace(mount.MountPoint))
                continue;
            log.Info($"Unmounting {mount.MountPoint}.");
            Run("umount", "-- " + Quote(mount.MountPoint), $"Could not unmount {mount.MountPoint}. Close files on that disk and try again.");
        }
    }

    private static void PrepareMac(PhysicalDisk disk, IOperationLog log)
    {
        log.Info($"Unmounting {disk.Id}.");
        Run("diskutil", "unmountDisk " + disk.Id, $"Could not unmount {disk.Id}.");
    }

    private static void Run(string file, string arguments, string failure)
    {
        var start = new ProcessStartInfo(file, arguments)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(start) ?? throw new DiskOperationException(failure);
        var error = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new DiskOperationException(failure + (string.IsNullOrWhiteSpace(error) ? "" : " " + error.Trim()));
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}

public static class Privileges
{
    public static bool IsElevated()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return WindowsAdministrator();
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                return geteuid() == 0;
        }
        catch
        {
            return false;
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static bool WindowsAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern uint geteuid();
}

[SupportedOSPlatform("windows")]
public static class WindowsShadowCopy
{
    public static IDisposable? TryAttach(PhysicalDisk disk, IOperationLog log, out IBlockDevice? reader)
    {
        reader = null;
        var shadows = new List<Shadow>();
        try
        {
            foreach (var partition in disk.Partitions)
            {
                if (string.IsNullOrWhiteSpace(partition.MountPoint) || partition.MountPoint.Length < 2 || partition.MountPoint[1] != ':')
                    continue;
                if (!string.Equals(partition.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase))
                    continue;
                var root = char.ToUpperInvariant(partition.MountPoint[0]) + ":\\";
                var created = Create(root);
                if (created == null)
                {
                    log.Warn($"No Volume Shadow Copy for {root}. That volume will be read live.");
                    continue;
                }

                var device = WindowsBlockDevice.OpenPath(created.Value.Device, write: false, partition.LengthBytes, disk.SectorSize);
                var volumeLength = ShadowVolumeLength(device, partition.LengthBytes, disk.SectorSize);
                shadows.Add(new Shadow(created.Value.Id, partition.OffsetBytes, partition.LengthBytes, volumeLength, device));
                log.Info($"Reading {root.TrimEnd('\\')} through shadow copy {created.Value.Device}.");
            }
        }
        catch (Exception ex)
        {
            foreach (var shadow in shadows)
                shadow.Dispose();
            log.Warn("Volume Shadow Copy is not available. " + ex.Message);
            return null;
        }

        if (shadows.Count == 0)
            return null;
        var raw = WindowsBlockDevice.Open(disk, write: false);
        reader = new ShadowedDisk(raw, shadows, disk.SizeBytes, disk.SectorSize, disk.DevicePath);
        return (ShadowedDisk)reader;
    }

    /// <summary>
    /// Bytes of the shadow volume that can actually be read. The device reports the whole partition, but NTFS keeps a
    /// backup boot sector in the partition's last sector, outside the filesystem, and reading it (or a trailing partial
    /// cluster) through the volume fails. The NTFS boot sector says how many sectors and clusters the filesystem has.
    /// </summary>
    internal static ulong ShadowVolumeLength(IBlockDevice device, ulong partitionLength, int sectorSize)
    {
        try
        {
            var boot = new byte[Math.Max(sectorSize, 512)];
            device.Read(0, boot);
            if (System.Text.Encoding.ASCII.GetString(boot, 3, 8) == "NTFS    ")
            {
                var bytesPerSector = BitConverter.ToUInt16(boot, 0x0B);
                var totalSectors = BitConverter.ToUInt64(boot, 0x28);
                var clusterBytes = (ulong)bytesPerSector * boot[0x0D];
                var length = totalSectors * bytesPerSector;
                // A trailing partial cluster cannot be read through the volume either; the raw disk supplies it.
                if (clusterBytes > 0)
                    length -= length % clusterBytes;
                if (length > 0 && length <= partitionLength)
                    return length;
            }
        }
        catch (DiskOperationException)
        {
        }

        return partitionLength > (ulong)sectorSize ? partitionLength - (ulong)sectorSize : partitionLength;
    }

    private static (string Id, string Device)? Create(string root)
    {
        var script = "$r = (Get-WmiObject -List Win32_ShadowCopy).Create('" + root + "', 'ClientAccessible'); if ($r.ReturnValue -ne 0) { exit 1 }; $s = Get-WmiObject Win32_ShadowCopy | Where-Object { $_.ID -eq $r.ShadowID }; Write-Output $r.ShadowID; Write-Output $s.DeviceObject";
        var start = new ProcessStartInfo("powershell", "-NoProfile -NonInteractive -Command \"" + script.Replace("\"", "\\\"") + "\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(start);
        if (process == null)
            return null;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(60000);
        if (process.ExitCode != 0)
            return null;
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length >= 2 ? (lines[0], lines[1]) : null;
    }

    private sealed class Shadow : IDisposable
    {
        public Shadow(string id, ulong offset, ulong length, ulong volumeLength, IBlockDevice device)
        {
            Id = id;
            Offset = offset;
            Length = length;
            VolumeLength = volumeLength;
            Device = device;
        }

        /// <summary>Bytes actually readable from the shadow volume (<= Length).</summary>
        public ulong VolumeLength { get; }

        public string Id { get; }
        public ulong Offset { get; }
        public ulong Length { get; }
        public IBlockDevice Device { get; }

        public void Dispose()
        {
            Device.Dispose();
            try
            {
                var script = "(Get-WmiObject Win32_ShadowCopy | Where-Object { $_.ID -eq '" + Id + "' }).Delete()";
                Process.Start(new ProcessStartInfo("powershell", "-NoProfile -NonInteractive -Command \"" + script + "\"") { UseShellExecute = false })?.WaitForExit(15000);
            }
            catch
            {
                // The shadow expires on its own if deletion fails.
            }
        }
    }

    private sealed class ShadowedDisk : IBlockDevice, IDisposable
    {
        private readonly IBlockDevice _raw;
        private readonly List<Shadow> _shadows;

        public ShadowedDisk(IBlockDevice raw, List<Shadow> shadows, ulong size, int sectorSize, string name)
        {
            _raw = raw;
            _shadows = shadows;
            SizeBytes = size;
            SectorSize = sectorSize;
            Name = name;
        }

        public string Name { get; }
        public ulong SizeBytes { get; }
        public int SectorSize { get; }

        public void Read(ulong offset, Span<byte> buffer)
        {
            var done = 0;
            while (done < buffer.Length)
            {
                var position = offset + (ulong)done;
                var shadow = _shadows.FirstOrDefault(item => position >= item.Offset && position < item.Offset + item.Length);
                var slice = buffer[done..];
                if (shadow == null)
                {
                    // Raw (unshadowed) region: stop at the start of the next shadowed partition so a read that
                    // spans a gap and a shadowed volume still reads the volume from its snapshot.
                    var next = _shadows.Where(item => item.Offset > position).Select(item => item.Offset).DefaultIfEmpty(ulong.MaxValue).Min();
                    var rawCount = (int)Math.Min((ulong)slice.Length, next - position);
                    _raw.Read(position, slice[..rawCount]);
                    done += rawCount;
                    continue;
                }

                var inside = (int)Math.Min((ulong)slice.Length, shadow.Offset + shadow.Length - position);
                var relative = position - shadow.Offset;
                // The shadow volume is a little shorter than its partition (NTFS keeps its backup boot sector in the
                // last sector of the partition, outside the volume), so read that tail from the raw disk instead.
                var fromShadow = relative >= shadow.VolumeLength ? 0 : (int)Math.Min((ulong)inside, shadow.VolumeLength - relative);
                if (fromShadow > 0)
                {
                    try
                    {
                        shadow.Device.Read(relative, slice[..fromShadow]);
                    }
                    catch (DiskOperationException ex)
                    {
                        throw new DiskOperationException(
                            $"{ex.Message} (shadow read at {relative}, {fromShadow} bytes; volume length {shadow.VolumeLength}, partition length {shadow.Length}, device length {(shadow.Device as WindowsBlockDevice)?.QueryLength()})");
                    }
                }
                if (fromShadow < inside)
                    _raw.Read(position + (ulong)fromShadow, slice[fromShadow..inside]);
                done += inside;
            }
        }

        public void Write(ulong offset, ReadOnlySpan<byte> buffer) =>
            throw new DiskOperationException("A shadow copy is read-only.");

        public void Flush() { }

        public void Dispose()
        {
            foreach (var shadow in _shadows)
                shadow.Dispose();
            _raw.Dispose();
        }
    }
}
