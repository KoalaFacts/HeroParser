using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using HeroParser.FixedWidths;

namespace HeroParser;

/// <summary>
/// Represents a single fixed-width row parsed from a <see cref="PipeReader"/>.
/// </summary>
/// <remarks>
/// Rows yielded by <see cref="FixedWidth.ReadFromPipeReaderAsync(PipeReader, FixedWidthReadOptions?, CancellationToken)"/>
/// borrow the active pipe/pooled buffer directly and are valid only until the next <c>MoveNextAsync</c> call or
/// enumerator disposal; call <see cref="Clone"/> to retain an independent copy across iterations.
/// Field access mirrors <see cref="FixedWidthByteSpanRow"/>, using byte offsets and lengths.
/// </remarks>
public readonly struct FixedWidthPipeRow
{
    private readonly ReadOnlyMemory<byte> data;
    private readonly FixedWidthReadOptions options;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal FixedWidthPipeRow(ReadOnlyMemory<byte> data, int recordNumber, int sourceLineNumber, FixedWidthReadOptions options)
    {
        this.data = data;
        this.options = options;
        RecordNumber = recordNumber;
        SourceLineNumber = sourceLineNumber;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal FixedWidthPipeRow(byte[] data, int recordNumber, int sourceLineNumber, FixedWidthReadOptions options)
        : this((ReadOnlyMemory<byte>)data, recordNumber, sourceLineNumber, options)
    {
    }

    /// <summary>Gets the 1-based record number.</summary>
    public int RecordNumber { get; }

    /// <summary>
    /// Gets the 1-based source line number where this record started.
    /// Only populated when <see cref="FixedWidthReadOptions.TrackSourceLineNumbers"/> is <see langword="true"/>.
    /// </summary>
    public int SourceLineNumber { get; }

    /// <summary>Gets the length of the record in bytes.</summary>
    public int Length => data.Length;

    /// <summary>Gets the raw record as a UTF-8 byte span.</summary>
    public ReadOnlySpan<byte> RawRecord => data.Span;

    /// <summary>
    /// Creates an independent copy of this row whose memory remains valid after the enumerator advances or is disposed.
    /// </summary>
    /// <returns>A detached <see cref="FixedWidthPipeRow"/> owning its own backing buffer.</returns>
    public FixedWidthPipeRow Clone()
    {
        if (options is null)
        {
            return default;
        }

        if (data.IsEmpty)
        {
            return new FixedWidthPipeRow(ReadOnlyMemory<byte>.Empty, RecordNumber, SourceLineNumber, options);
        }

        byte[] copy = GC.AllocateUninitializedArray<byte>(data.Length);
        data.Span.CopyTo(copy);
        return new FixedWidthPipeRow(copy, RecordNumber, SourceLineNumber, options);
    }

    /// <summary>
    /// Gets a field at the specified byte position using the default padding options.
    /// </summary>
    public FixedWidthByteSpanColumn GetField(int start, int length)
    {
        char padChar = options.DefaultPadChar;
        if (padChar <= 0x7F)
            return GetField(start, length, (byte)padChar, options.DefaultAlignment);

        // The configured default is a Unicode character, not a padding byte.
        // Preserve complete UTF-8 sequences and never truncate it to a low byte.
        var raw = GetField(start, length, 0, FieldAlignment.None);
        return new FixedWidthByteSpanColumn(
            FixedWidthByteSpanRow.TrimUnicodePadding(raw.ByteSpan, padChar, options.DefaultAlignment));
    }

    /// <summary>
    /// Gets a field at the specified byte position with custom padding options.
    /// </summary>
    public FixedWidthByteSpanColumn GetField(int start, int length, byte padByte, FieldAlignment alignment)
    {
        if (start < 0)
            throw new ArgumentOutOfRangeException(nameof(start), start, "Start position cannot be negative.");

        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length), length, "Field length cannot be negative.");

        int recordLength = data.Length;
        long fieldEnd = (long)start + length;
        if (fieldEnd > recordLength)
        {
            if (!options.AllowShortRows)
            {
                throw new FixedWidthException(
                    FixedWidthErrorCode.FieldOutOfBounds,
                    $"Field at position {start} with length {length} extends beyond the record length ({recordLength}). " +
                    $"Enable AllowShortRows to handle short records gracefully.",
                    RecordNumber,
                    SourceLineNumber);
            }

            if (start >= recordLength)
            {
                return new FixedWidthByteSpanColumn([]);
            }
        }

        int actualLength = Math.Min(length, recordLength - start);
        ReadOnlySpan<byte> span = data.Span.Slice(start, actualLength);

        span = alignment switch
        {
            FieldAlignment.Left => TrimEnd(span, padByte),
            FieldAlignment.Right => TrimStart(span, padByte),
            FieldAlignment.Center => Trim(span, padByte),
            FieldAlignment.None => span,
            _ => span
        };

        return new FixedWidthByteSpanColumn(span);
    }

    /// <summary>
    /// Gets the raw field at the specified byte position without trimming.
    /// </summary>
    public FixedWidthByteSpanColumn GetRawField(int start, int length)
        => GetField(start, length, 0, FieldAlignment.None);

    /// <summary>
    /// Converts the entire record to a UTF-8 decoded string.
    /// </summary>
    public string ToDecodedString() => System.Text.Encoding.UTF8.GetString(data.Span);

    private static ReadOnlySpan<byte> TrimStart(ReadOnlySpan<byte> span, byte padByte)
    {
        int start = 0;
        while (start < span.Length && span[start] == padByte)
        {
            start++;
        }

        return span[start..];
    }

    private static ReadOnlySpan<byte> TrimEnd(ReadOnlySpan<byte> span, byte padByte)
    {
        int end = span.Length;
        while (end > 0 && span[end - 1] == padByte)
        {
            end--;
        }

        return span[..end];
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> span, byte padByte)
        => TrimEnd(TrimStart(span, padByte), padByte);
}
