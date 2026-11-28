using Microsoft.Win32.SafeHandles;

namespace LethalDupe.Platform;

public sealed class UnixBlockDevice : IBlockDevice
{
    private readonly SafeFileHandle _handle;
    private readonly bool _write;

    private UnixBlockDevice(SafeFileHandle handle, string name, ulong size, int sectorSize, bool write)
    {
        _handle = handle;
        _write = write;
        Name = name;
        SizeBytes = size;
        SectorSize = sectorSize;
    }

    public string Name { get; }
    public ulong SizeBytes { get; }
    public int SectorSize { get; }

    public static UnixBlockDevice Open(PhysicalDisk disk, bool write)
    {
        var handle = OpenHandle(disk.DevicePath, write);
        var actual = TrySize(handle);
        if (actual != null)
            DiskIdentity.EnsureReportedSize(disk.SizeBytes, actual.Value, disk.DevicePath);
        return new UnixBlockDevice(handle, disk.DevicePath, actual ?? disk.SizeBytes, disk.SectorSize, write);
    }

    public void Read(ulong offset, Span<byte> buffer)
    {
        Validate(offset, buffer.Length);
        var read = 0;
        while (read < buffer.Length)
        {
            var n = RandomAccess.Read(_handle, buffer[read..], (long)offset + read);
            if (n == 0)
                throw new DiskOperationException($"Short read on {Name} at {ByteSize.Format(offset + (ulong)read)}.");
            read += n;
        }
    }

    public void Write(ulong offset, ReadOnlySpan<byte> buffer)
    {
        if (!_write)
            throw new DiskOperationException($"{Name} is open read-only.");
        Validate(offset, buffer.Length);
        RandomAccess.Write(_handle, buffer, (long)offset);
    }

    public void Flush()
    {
        if (!_write)
            return;
        if (fsync((int)_handle.DangerousGetHandle()) != 0)
            throw new DiskOperationException($"Could not flush {Name}.");
    }

    public void Dispose() => _handle.Dispose();

    private static SafeFileHandle OpenHandle(string path, bool write)
    {
        try
        {
            return OpenOne(path, write);
        }
        catch (Exception first) when (path.Contains("/rdisk", StringComparison.Ordinal))
        {
            try
            {
                return OpenOne(path.Replace("/rdisk", "/disk", StringComparison.Ordinal), write);
            }
            catch (Exception second)
            {
                throw new DiskOperationException($"Cannot open {path}. {first.Message}", second);
            }
        }
    }

    private static SafeFileHandle OpenOne(string path, bool write)
    {
        try
        {
            return File.OpenHandle(
                path,
                FileMode.Open,
                write ? FileAccess.ReadWrite : FileAccess.Read,
                FileShare.ReadWrite,
                FileOptions.WriteThrough);
        }
        catch (Exception ex)
        {
            throw new DiskOperationException($"Cannot open {path}. {ex.Message}", ex);
        }
    }

    private static ulong? TrySize(SafeFileHandle handle)
    {
        var size = lseek((int)handle.DangerousGetHandle(), 0, 2);
        lseek((int)handle.DangerousGetHandle(), 0, 0);
        return size > 0 ? (ulong)size : null;
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int fsync(int fd);

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern long lseek(int fd, long offset, int whence);

    private void Validate(ulong offset, int length)
    {
        if (length < 0 || offset > SizeBytes || SizeBytes - offset < (ulong)length)
            throw new DiskOperationException($"Read or write on {Name} is outside the device.");
    }
}
