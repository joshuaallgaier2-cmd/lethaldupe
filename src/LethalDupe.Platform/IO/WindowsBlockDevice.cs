using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace LethalDupe.Platform;

[SupportedOSPlatform("windows")]
public sealed class WindowsBlockDevice : IBlockDevice
{
    private readonly SafeFileHandle _handle;
    private readonly bool _write;
    private readonly bool _tookOffline;

    private WindowsBlockDevice(SafeFileHandle handle, string name, ulong size, int sectorSize, bool write)
    {
        _handle = handle;
        _write = write;
        // A raw write into a region that a mounted volume owns fails with "Access is denied", and Windows
        // remounts (or mounts the new partitions of) the disk as soon as the layout changes. Take a
        // physical disk offline for the duration of a write so the copy and verify can run, then bring it back.
        if (write && name.StartsWith(@"\\.\PhysicalDrive", StringComparison.OrdinalIgnoreCase))
            _tookOffline = WindowsNative.SetDiskOffline(handle, true);
        Name = name;
        SizeBytes = size;
        SectorSize = sectorSize;
    }

    public string Name { get; }
    public ulong SizeBytes { get; }
    public int SectorSize { get; }

    public static WindowsBlockDevice Open(PhysicalDisk disk, bool write) =>
        OpenPath(disk.DevicePath, write, disk.SizeBytes, disk.SectorSize);

    public static WindowsBlockDevice OpenPath(string path, bool write, ulong size, int sectorSize)
    {
        var handle = WindowsNative.OpenDevice(path, write);
        return new WindowsBlockDevice(handle, path, size, sectorSize, write);
    }

    public void Read(ulong offset, Span<byte> buffer)
    {
        Validate(offset, buffer.Length);
        WindowsNative.Read(_handle, offset, buffer);
    }

    public void Write(ulong offset, ReadOnlySpan<byte> buffer)
    {
        if (!_write)
            throw new DiskOperationException($"{Name} is open read-only.");
        Validate(offset, buffer.Length);
        WindowsNative.Write(_handle, offset, buffer);
    }

    /// <summary>The length the OS reports for this device (IOCTL_DISK_GET_LENGTH_INFO), or null if unavailable.</summary>
    public ulong? QueryLength()
    {
        var output = new byte[8];
        return WindowsNative.TryControl(_handle, 0x0007405C, null, output, out var returned) && returned == 8
            ? BitConverter.ToUInt64(output, 0)
            : null;
    }

    public void Flush()
    {
        if (_write)
            WindowsNative.Flush(_handle);
    }

    public void Dispose()
    {
        if (_tookOffline)
        {
            WindowsNative.SetDiskOffline(_handle, false);
            WindowsNative.UpdateDiskProperties(_handle);
        }

        _handle.Dispose();
    }

    private void Validate(ulong offset, int length)
    {
        if (length < 0 || offset > SizeBytes || SizeBytes - offset < (ulong)length)
            throw new DiskOperationException($"Read or write on {Name} is outside the device.");
    }
}

[SupportedOSPlatform("windows")]
internal static partial class WindowsNative
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint OpenExisting = 3;
    private const uint NoBuffering = 0x20000000;
    private const uint WriteThrough = 0x80000000;

    public static SafeFileHandle OpenDevice(string path, bool write)
    {
        var handle = CreateFileW(
            path,
            write ? GenericRead | GenericWrite : GenericRead,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            NoBuffering | WriteThrough,
            IntPtr.Zero);
        if (handle.IsInvalid)
            throw new DiskOperationException($"Cannot open {path}. {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        return handle;
    }

    public static void Read(SafeFileHandle handle, ulong offset, Span<byte> buffer)
    {
        var copy = new byte[buffer.Length];
        var pinned = GCHandle.Alloc(copy, GCHandleType.Pinned);
        try
        {
            if (!SetFilePointerEx(handle, checked((long)offset), out _, 0))
                throw new DiskOperationException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
            if (!ReadFile(handle, pinned.AddrOfPinnedObject(), (uint)copy.Length, out var read, IntPtr.Zero) || read != copy.Length)
                throw new DiskOperationException($"Short read. {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            copy.CopyTo(buffer);
        }
        finally
        {
            pinned.Free();
        }
    }

    public static void Write(SafeFileHandle handle, ulong offset, ReadOnlySpan<byte> buffer)
    {
        if (!SetFilePointerEx(handle, checked((long)offset), out _, 0))
            throw new DiskOperationException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
        var copy = buffer.ToArray();
        var pinned = GCHandle.Alloc(copy, GCHandleType.Pinned);
        try
        {
            if (!WriteFile(handle, pinned.AddrOfPinnedObject(), (uint)copy.Length, out var written, IntPtr.Zero) || written != copy.Length)
                throw new DiskOperationException($"Short write. {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        }
        finally
        {
            pinned.Free();
        }
    }

    private const uint IoctlDiskSetDiskAttributes = 0x0007C0F4;
    private const uint IoctlDiskUpdateProperties = 0x00070140;

    /// <summary>Sets or clears the (non-persistent) offline attribute of a physical disk. Returns true if it changed.</summary>
    public static bool SetDiskOffline(SafeFileHandle handle, bool offline)
    {
        // SET_DISK_ATTRIBUTES: Version(4)=40, Persist(1)+pad(3), Attributes(8), AttributesMask(8), Reserved[4](16)
        var input = new byte[40];
        BitConverter.GetBytes(40).CopyTo(input, 0);
        BitConverter.GetBytes(offline ? 1UL : 0UL).CopyTo(input, 8);
        BitConverter.GetBytes(1UL).CopyTo(input, 16);
        return TryControl(handle, IoctlDiskSetDiskAttributes, input, new byte[1], out _);
    }

    public static void UpdateDiskProperties(SafeFileHandle handle) =>
        TryControl(handle, IoctlDiskUpdateProperties, null, new byte[1], out _);

    public static void Flush(SafeFileHandle handle)
    {
        if (!FlushFileBuffers(handle))
            throw new DiskOperationException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
    }

    public static bool TryControl(SafeFileHandle handle, uint code, byte[]? input, byte[] output, out uint returned)
    {
        var inputHandle = input == null ? default : GCHandle.Alloc(input, GCHandleType.Pinned);
        var outputHandle = GCHandle.Alloc(output, GCHandleType.Pinned);
        try
        {
            return DeviceIoControl(
                handle,
                code,
                input == null ? IntPtr.Zero : inputHandle.AddrOfPinnedObject(),
                (uint)(input?.Length ?? 0),
                outputHandle.AddrOfPinnedObject(),
                (uint)output.Length,
                out returned,
                IntPtr.Zero);
        }
        finally
        {
            if (input != null)
                inputHandle.Free();
            outputHandle.Free();
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFilePointerEx(SafeFileHandle handle, long distance, out long newPosition, uint method);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadFile(SafeFileHandle handle, IntPtr buffer, uint toRead, out uint read, IntPtr overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WriteFile(SafeFileHandle handle, IntPtr buffer, uint toWrite, out uint written, IntPtr overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlushFileBuffers(SafeFileHandle handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
}
