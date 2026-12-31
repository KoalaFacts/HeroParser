using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// Writes the ZIP container of an .xlsx package, one part at a time.
/// </summary>
/// <remarks>
/// <see cref="System.IO.Compression.ZipArchive"/> accepts only uncompressed input, so it cannot carry parts from
/// <see cref="XlsxDeflater"/>. Sizes go into the part's own header where the stream allows it, and into a data
/// descriptor after the part otherwise, as ZipArchive does.
/// </remarks>
internal sealed class XlsxPackageWriter : IDisposable
{
    private const ushort VERSION_DEFLATE = 20;
    private const ushort VERSION_ZIP64 = 45;
    private const ushort FLAG_DATA_DESCRIPTOR = 8;
    private const ushort METHOD_DEFLATE = 8;
    private const int LOCAL_HEADER_SIZE = 30;
    private const int FLAG_OFFSET = 6;
    private const int CRC_OFFSET = 14;

    private readonly Stream stream;
    private readonly bool leaveOpen;
    private readonly bool canSeek;
    private readonly uint timestamp;
    private readonly List<Part> parts = [];
    private readonly XlsxDeflater deflater = new();
    private byte[] output = ArrayPool<byte>.Shared.Rent(XlsxDeflater.MaxOutputSize(XlsxDeflater.MAX_BLOCK_SIZE));
    private long position;
    private Part? current;
    private bool headerWritten;
    private bool disposed;

    public XlsxPackageWriter(Stream stream, bool leaveOpen)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite)
            throw new ArgumentException("The stream must be writable.", nameof(stream));

        this.stream = stream;
        this.leaveOpen = leaveOpen;
        canSeek = stream.CanSeek;
        position = canSeek ? stream.Position : 0;
        timestamp = ToDosTime(DateTime.Now);
    }

    /// <summary>Starts a part. The previous part must have been completed.</summary>
    public XlsxPartWriter OpenPart(string name)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (current is not null)
            throw new IOException($"Package part '{current.Name}' is still open. Close it before starting '{name}'.");

        current = new Part(name, position);
        headerWritten = false;
        deflater.Reset();
        return new XlsxPartWriter(this);
    }

    /// <summary>Compresses and writes the next bytes of the open part; <paramref name="final"/> completes the part.</summary>
    internal void WriteBlock(byte[] buffer, int start, int end, bool final, ReadOnlySpan<uint> hints)
    {
        var part = current ?? throw new InvalidOperationException("No package part is open.");
        part.Crc.Append(buffer.AsSpan(start, end - start));
        int written = deflater.Compress(buffer, start, end, final, output, hints);
        part.Size += end - start;
        part.CompressedSize += written;

        if (!headerWritten)
        {
            // A part that fits one block is complete here, so its header can be too.
            if (!final && !canSeek)
                part.Flags = FLAG_DATA_DESCRIPTOR;
            WriteLocalHeader(part, sizesKnown: final);
            Write(output.AsSpan(0, written));
            headerWritten = true;
        }
        else
        {
            Write(output.AsSpan(0, written));
            if (final)
                CompleteSizes(part);
        }

        if (final)
        {
            parts.Add(part);
            current = null;
        }
    }

    /// <summary>Writes the central directory and closes the package.</summary>
    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        try
        {
            WriteCentralDirectory();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
            output = [];
            deflater.Dispose();
            if (!leaveOpen)
                stream.Dispose();
        }
    }

    private void WriteLocalHeader(Part part, bool sizesKnown)
    {
        Span<byte> header = stackalloc byte[LOCAL_HEADER_SIZE];
        header.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], VERSION_DEFLATE);
        BinaryPrimitives.WriteUInt16LittleEndian(header[FLAG_OFFSET..], part.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], METHOD_DEFLATE);
        BinaryPrimitives.WriteUInt32LittleEndian(header[10..], timestamp);
        if (sizesKnown)
            WriteSizes(header[CRC_OFFSET..], part);
        byte[] name = Encoding.ASCII.GetBytes(part.Name);
        BinaryPrimitives.WriteUInt16LittleEndian(header[26..], (ushort)name.Length);
        Write(header);
        Write(name);
    }

    private void CompleteSizes(Part part)
    {
        bool zip64 = part.Size >= uint.MaxValue || part.CompressedSize >= uint.MaxValue;
        if (canSeek)
        {
            // The header has no room for 64-bit sizes, so such a part switches to a data descriptor.
            Span<byte> patch = stackalloc byte[12];
            if (zip64)
            {
                part.Flags = FLAG_DATA_DESCRIPTOR;
                BinaryPrimitives.WriteUInt16LittleEndian(patch, part.Flags);
                patch = patch[..2];
            }
            else
            {
                WriteSizes(patch, part);
            }

            stream.Position = part.Offset + (zip64 ? FLAG_OFFSET : CRC_OFFSET);
            stream.Write(patch);
            stream.Position = position;
            if (!zip64)
                return;
        }

        Span<byte> descriptor = stackalloc byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(descriptor, 0x08074b50);
        if (zip64)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[4..], part.Crc.Value);
            BinaryPrimitives.WriteInt64LittleEndian(descriptor[8..], part.CompressedSize);
            BinaryPrimitives.WriteInt64LittleEndian(descriptor[16..], part.Size);
        }
        else
        {
            WriteSizes(descriptor[4..], part);
            descriptor = descriptor[..16];
        }

        Write(descriptor);
    }

    private static void WriteSizes(Span<byte> target, Part part)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(target, part.Crc.Value);
        BinaryPrimitives.WriteUInt32LittleEndian(target[4..], (uint)part.CompressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(target[8..], (uint)part.Size);
    }

    private void WriteCentralDirectory()
    {
        long directoryStart = position;
        foreach (var part in parts)
            WriteDirectoryEntry(part);

        long directorySize = position - directoryStart;
        if (parts.Count >= ushort.MaxValue || directoryStart >= uint.MaxValue || directorySize >= uint.MaxValue)
            WriteZip64End(directoryStart, directorySize);

        Span<byte> end = stackalloc byte[22];
        end.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06054b50);
        ushort count = (ushort)Math.Min(parts.Count, ushort.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(end[8..], count);
        BinaryPrimitives.WriteUInt16LittleEndian(end[10..], count);
        BinaryPrimitives.WriteUInt32LittleEndian(end[12..], (uint)Math.Min(directorySize, uint.MaxValue));
        BinaryPrimitives.WriteUInt32LittleEndian(end[16..], (uint)Math.Min(directoryStart, uint.MaxValue));
        Write(end);
    }

    private void WriteDirectoryEntry(Part part)
    {
        // The ZIP64 extra field holds only the values that do not fit their 32-bit field, in this order.
        Span<byte> extra = stackalloc byte[28];
        int extraLength = 4;
        uint size = Narrow(part.Size, extra, ref extraLength);
        uint compressedSize = Narrow(part.CompressedSize, extra, ref extraLength);
        uint offset = Narrow(part.Offset, extra, ref extraLength);
        bool zip64 = extraLength > 4;
        BinaryPrimitives.WriteUInt16LittleEndian(extra, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(extra[2..], (ushort)(extraLength - 4));
        extra = zip64 ? extra[..extraLength] : [];

        byte[] name = Encoding.ASCII.GetBytes(part.Name);
        ushort version = zip64 ? VERSION_ZIP64 : VERSION_DEFLATE;
        Span<byte> entry = stackalloc byte[46];
        entry.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(entry, 0x02014b50);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], version);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[6..], version);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[8..], part.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[10..], METHOD_DEFLATE);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], timestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[16..], part.Crc.Value);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[20..], compressedSize);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[24..], size);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[28..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[30..], (ushort)extra.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[42..], offset);
        Write(entry);
        Write(name);
        Write(extra);
    }

    private static uint Narrow(long value, Span<byte> extra, ref int extraLength)
    {
        if (value < uint.MaxValue)
            return (uint)value;

        BinaryPrimitives.WriteInt64LittleEndian(extra[extraLength..], value);
        extraLength += 8;
        return uint.MaxValue;
    }

    private void WriteZip64End(long directoryStart, long directorySize)
    {
        long recordStart = position;
        Span<byte> end = stackalloc byte[56 + 20];
        end.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06064b50);
        BinaryPrimitives.WriteInt64LittleEndian(end[4..], 56 - 12);
        BinaryPrimitives.WriteUInt16LittleEndian(end[12..], VERSION_ZIP64);
        BinaryPrimitives.WriteUInt16LittleEndian(end[14..], VERSION_ZIP64);
        BinaryPrimitives.WriteInt64LittleEndian(end[24..], parts.Count);
        BinaryPrimitives.WriteInt64LittleEndian(end[32..], parts.Count);
        BinaryPrimitives.WriteInt64LittleEndian(end[40..], directorySize);
        BinaryPrimitives.WriteInt64LittleEndian(end[48..], directoryStart);

        var locator = end[56..];
        BinaryPrimitives.WriteUInt32LittleEndian(locator, 0x07064b50);
        BinaryPrimitives.WriteInt64LittleEndian(locator[8..], recordStart);
        BinaryPrimitives.WriteUInt32LittleEndian(locator[16..], 1);
        Write(end);
    }

    private void Write(ReadOnlySpan<byte> data)
    {
        stream.Write(data);
        position += data.Length;
    }

    private static uint ToDosTime(DateTime time)
        // DOS dates cover 1980 to 2107.
        => time.Year is < 1980 or > 2107
            ? 1u << 21 | 1u << 16
            : (uint)(time.Year - 1980) << 25 | (uint)time.Month << 21 | (uint)time.Day << 16
                | (uint)time.Hour << 11 | (uint)time.Minute << 5 | (uint)time.Second >> 1;

    private sealed class Part(string name, long offset)
    {
        public XlsxCrc32 Crc;

        public string Name { get; } = name;
        public long Offset { get; } = offset;
        public long Size { get; set; }
        public long CompressedSize { get; set; }
        public ushort Flags { get; set; }
    }
}
