namespace LethalDupe.Core;

public interface IBlockDevice : IDisposable
{
    string Name { get; }
    ulong SizeBytes { get; }
    int SectorSize { get; }
    void Read(ulong offset, Span<byte> buffer);
    void Write(ulong offset, ReadOnlySpan<byte> buffer);
    void Flush();
}

public sealed class MemoryBlockDevice : IBlockDevice
{
    private readonly byte[] _data;

    public MemoryBlockDevice(int size, int sectorSize = 512, byte fill = 0, string name = "memory")
    {
        if (size < 0)
            throw new ArgumentOutOfRangeException(nameof(size));
        _data = new byte[size];
        if (fill != 0)
            Array.Fill(_data, fill);
        SectorSize = sectorSize;
        Name = name;
    }

    public string Name { get; }
    public ulong SizeBytes => (ulong)_data.Length;
    public int SectorSize { get; }
    public byte[] Bytes => _data;

    public void Read(ulong offset, Span<byte> buffer)
    {
        Validate(offset, buffer.Length);
        _data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
    }

    public void Write(ulong offset, ReadOnlySpan<byte> buffer)
    {
        Validate(offset, buffer.Length);
        buffer.CopyTo(_data.AsSpan((int)offset));
    }

    public void Flush() { }
    public void Dispose() { }

    private void Validate(ulong offset, int length)
    {
        if (length < 0 || offset > SizeBytes || SizeBytes - offset < (ulong)length)
            throw new DiskOperationException($"Read or write on {Name} is outside the device ({ByteSize.Format(offset)} + {length}).");
    }
}

/// <summary>
/// Block device that stores only non-zero blocks. Sample disks can advertise a
/// realistic size without allocating the whole disk.
/// </summary>
public sealed class SparseBlockDevice : IBlockDevice
{
    private readonly Dictionary<long, byte[]> _blocks = [];
    private readonly int _blockSize;

    public SparseBlockDevice(ulong size, int sectorSize = 512, int blockSize = 4096, string name = "sparse")
    {
        if (blockSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(blockSize));
        SizeBytes = size;
        SectorSize = sectorSize;
        _blockSize = blockSize;
        Name = name;
    }

    public string Name { get; }
    public ulong SizeBytes { get; }
    public int SectorSize { get; }
    public int StoredBlocks => _blocks.Count;

    public void Read(ulong offset, Span<byte> buffer)
    {
        Validate(offset, buffer.Length);
        var filled = 0;
        while (filled < buffer.Length)
        {
            var position = offset + (ulong)filled;
            var index = (long)(position / (ulong)_blockSize);
            var blockOffset = (int)(position % (ulong)_blockSize);
            var take = Math.Min(buffer.Length - filled, _blockSize - blockOffset);
            var destination = buffer.Slice(filled, take);
            if (_blocks.TryGetValue(index, out var block))
                block.AsSpan(blockOffset, take).CopyTo(destination);
            else
                destination.Clear();
            filled += take;
        }
    }

    public void Write(ulong offset, ReadOnlySpan<byte> buffer)
    {
        Validate(offset, buffer.Length);
        var filled = 0;
        while (filled < buffer.Length)
        {
            var position = offset + (ulong)filled;
            var index = (long)(position / (ulong)_blockSize);
            var blockOffset = (int)(position % (ulong)_blockSize);
            var take = Math.Min(buffer.Length - filled, _blockSize - blockOffset);
            var slice = buffer.Slice(filled, take);
            var allZero = slice.IndexOfAnyExcept((byte)0) < 0;
            if (!_blocks.TryGetValue(index, out var block))
            {
                if (!allZero)
                {
                    block = new byte[_blockSize];
                    slice.CopyTo(block.AsSpan(blockOffset));
                    _blocks[index] = block;
                }
            }
            else
            {
                slice.CopyTo(block.AsSpan(blockOffset));
                if (block.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                    _blocks.Remove(index);
            }

            filled += take;
        }
    }

    public void Flush() { }
    public void Dispose() { }

    private void Validate(ulong offset, int length)
    {
        if (length < 0 || offset > SizeBytes || SizeBytes - offset < (ulong)length)
            throw new DiskOperationException($"Read or write on {Name} is outside the device ({ByteSize.Format(offset)} + {length}).");
    }
}
