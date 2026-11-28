namespace LethalDupe.Core;

public static class MountRules
{
    public static string Normalize(string? mount)
    {
        if (string.IsNullOrWhiteSpace(mount))
            return "";
        var text = mount.Replace('\\', '/').Trim();
        if (text.Length > 1)
            text = text.TrimEnd('/');
        return text;
    }

    public static bool IsProtected(string? mountPoint, string? systemDrive)
    {
        var mount = Normalize(mountPoint);
        if (mount is "/" or "/boot" or "/boot/efi" or "/usr" or "/System" or "/System/Volumes/Data" or "/System/Volumes/VM" or "/private/var/vm")
            return true;
        if (string.IsNullOrWhiteSpace(systemDrive))
            return false;
        var system = Normalize(systemDrive);
        return system.Length > 0 && string.Equals(mount, system, StringComparison.OrdinalIgnoreCase);
    }

    public static bool DiskHostsProtectedMount(string diskId, IEnumerable<MountedVolume> mounts, string? systemDrive)
    {
        foreach (var mount in mounts)
        {
            if (!string.Equals(mount.DiskId, diskId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsProtected(mount.MountPoint, systemDrive))
                return true;
        }

        return false;
    }
}
