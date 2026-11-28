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

    private WindowsBlockDevice(SafeFileHandle handle, string name, ulong size, int sectorSize, bool write)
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

    public void Flush()
    {
        if (_write)
            WindowsNative.Flush(_handle);
    }

    public void Dispose() => _handle.Dispose();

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
