using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// Buffered UTF-8 output for one XML part of an .xlsx package. Completing it is the caller's job: see <see cref="Complete"/>.
/// </summary>
internal sealed class XlsxPartWriter : IDisposable
{
    // Three bytes per UTF-16 unit is the UTF-8 worst case, so this many always fit one block.
    private const int MAX_CHARS_PER_WRITE = XlsxDeflater.MAX_BLOCK_SIZE / 8;

    private const int MAX_HINTS = 16384;
    private const int MAX_SLOTS = 2048;

    // Everything XML text needs escaped or rejected, plus surrogates, which must be checked for pairing.
    private static readonly SearchValues<char> notPlainText = SearchValues.Create(CreateNotPlainText());

    private readonly XlsxPackageWriter package;
    // The bytes the compressor may still refer to, then the block being filled, then slack the compressor reads.
    private byte[] buffer = ArrayPool<byte>.Shared.Rent(XlsxDeflater.WINDOW_SIZE + XlsxDeflater.MAX_BLOCK_SIZE + XlsxDeflater.INPUT_SLACK);
    // For the compressor: where in this block text repeats, and where each slot was last marked in the part.
    private uint[] hints = ArrayPool<uint>.Shared.Rent(MAX_HINTS);
    private uint[] marks = ArrayPool<uint>.Shared.Rent(MAX_SLOTS);
    private int hintCount;
    private int blockStart;
    private int blockEnd = XlsxDeflater.MAX_BLOCK_SIZE;
    private int position;
    private long flushedBytes;
    private bool completed;

    public XlsxPartWriter(XlsxPackageWriter package)
    {
        this.package = package;
        marks.AsSpan(0, MAX_SLOTS).Clear();
    }

    /// <summary>Uncompressed bytes written so far.</summary>
    public long BytesWritten => flushedBytes + (position - blockStart);

    /// <summary>
    /// Returns at least <paramref name="size"/> free bytes; <see cref="Advance"/> commits what was used.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetSpan(int size)
    {
        if (blockEnd - position < size)
            Flush();
        return buffer.AsSpan(position);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count) => position += count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.Length > blockEnd - position)
        {
            WriteLarge(data);
            return;
        }

        data.CopyTo(buffer.AsSpan(position));
        position += data.Length;
    }

    /// <summary>
    /// Tells the compressor that what follows here repeats what followed the last mark of the same slot, such as the
    /// tags after the same column's value one row earlier.
    /// </summary>
    /// <param name="slot">Identifies the place in the repeating structure. Slots past a fixed number are ignored.</param>
    /// <param name="offset">How far the place is ahead of the committed output.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void MarkRepeat(int slot, int offset = 0)
    {
        if ((uint)slot >= MAX_SLOTS || hintCount >= MAX_HINTS)
            return;

        // The position in the part, plus a window so that no slot starts out within reach. It may wrap around after
        // 4 GB, because the compressor checks every hint.
        int blockOffset = position + offset - blockStart;
        uint place = (uint)flushedBytes + (uint)blockOffset + XlsxDeflater.WINDOW_SIZE + 1;
        uint distance = place - marks[slot];
        marks[slot] = place;
        if (distance - 1 < XlsxDeflater.WINDOW_SIZE && blockOffset < XlsxDeflater.MAX_BLOCK_SIZE)
            hints[hintCount++] = XlsxDeflater.CreateHint(blockOffset, (int)distance);
    }

    public void Write(int value)
    {
        value.TryFormat(GetSpan(11), out int written, provider: CultureInfo.InvariantCulture);
        position += written;
    }

    /// <summary>Writes text with XML escaping, rejecting characters that XML 1.0 cannot carry.</summary>
    public void WriteEscaped(ReadOnlySpan<char> value)
    {
        while (true)
        {
            int special = value.IndexOfAny(notPlainText);
            if (special < 0)
            {
                WriteUtf8(value);
                return;
            }

            WriteUtf8(value[..special]);
            value = value[special..];

            int consumed = 1;
            switch (value[0])
            {
                case '&':
                    Write("&amp;"u8);
                    break;
                case '<':
                    Write("&lt;"u8);
                    break;
                case '>':
                    Write("&gt;"u8);
                    break;
                case '\r':
                    Write("&#xD;"u8);
                    break;
                default:
                    if (!char.IsSurrogate(value[0]))
                        ThrowInvalidCharacter(value[0]);
                    if (value.Length < 2 || !char.IsSurrogatePair(value[0], value[1]))
                        ThrowUnpairedSurrogate();
                    WriteUtf8(value[..2]);
                    consumed = 2;
                    break;
            }

            value = value[consumed..];
        }
    }

    /// <summary>Writes a value inside double quotes, escaping what an XML reader would otherwise change.</summary>
    public void WriteEscapedAttribute(ReadOnlySpan<char> value)
    {
        while (true)
        {
            int special = value.IndexOfAny("\"\t\n");
            if (special < 0)
            {
                WriteEscaped(value);
                return;
            }

            WriteEscaped(value[..special]);
            Write(value[special] switch { '"' => "&quot;"u8, '\t' => "&#x9;"u8, _ => "&#xA;"u8 });
            value = value[(special + 1)..];
        }
    }

    /// <summary>Writes the end of an opening <c>t</c> tag, keeping leading and trailing white space significant.</summary>
    public void WriteTextTagEnd(ReadOnlySpan<char> text)
        => Write(!text.IsEmpty && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]))
            ? " xml:space=\"preserve\">"u8
            : ">"u8);

    /// <summary>Writes the remaining bytes and ends the part.</summary>
    public void Complete()
    {
        if (completed)
            return;

        completed = true;
        package.WriteBlock(buffer, blockStart, position, final: true, hints.AsSpan(0, hintCount));
        hintCount = 0;
        flushedBytes += position - blockStart;
        blockStart = position;
    }

    /// <summary>Completes the part if needed and returns the buffer.</summary>
    public void Dispose()
    {
        if (buffer.Length == 0)
            return;

        try
        {
            Complete();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            ArrayPool<uint>.Shared.Return(hints);
            ArrayPool<uint>.Shared.Return(marks);
            buffer = [];
            hints = marks = [];
            blockStart = blockEnd = position = 0;
        }
    }

    private void Flush()
    {
        ObjectDisposedException.ThrowIf(completed, this);
        package.WriteBlock(buffer, blockStart, position, final: false, hints.AsSpan(0, hintCount));
        hintCount = 0;
        flushedBytes += position - blockStart;

        int kept = Math.Min(position, XlsxDeflater.WINDOW_SIZE);
        Buffer.BlockCopy(buffer, position - kept, buffer, 0, kept);
        blockStart = position = kept;
        blockEnd = kept + XlsxDeflater.MAX_BLOCK_SIZE;
    }

    private void WriteUtf8(ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty)
        {
            int count = Math.Min(text.Length, MAX_CHARS_PER_WRITE);
            if (count < text.Length && char.IsHighSurrogate(text[count - 1]))
                count--;

            // GetSpan may move the position, so it has to run before the position is read.
            Span<byte> destination = GetSpan(count * 3);
            position += Encoding.UTF8.GetBytes(text[..count], destination);
            text = text[count..];
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteLarge(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int count = Math.Min(data.Length, blockEnd - position);
            data[..count].CopyTo(buffer.AsSpan(position));
            position += count;
            data = data[count..];
            if (!data.IsEmpty)
                Flush();
        }
    }

    private static string CreateNotPlainText()
    {
        var result = new StringBuilder("&<>\r\uFFFE\uFFFF");
        for (char c = '\0'; c < ' '; c++)
        {
            if (c is not ('\t' or '\n' or '\r'))
                result.Append(c);
        }
        for (int c = 0xD800; c <= 0xDFFF; c++)
            result.Append((char)c);
        return result.ToString();
    }

    [DoesNotReturn]
    private static void ThrowInvalidCharacter(char ch)
        => throw new ArgumentException($"String contains invalid XML character 0x{(int)ch:X4}.", "value");

    [DoesNotReturn]
    private static void ThrowUnpairedSurrogate()
        => throw new ArgumentException("String contains an unpaired Unicode surrogate character which is invalid in XML.", "value");
}
