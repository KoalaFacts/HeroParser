using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace HeroParser.JsonLines.Reading.Binders;

/// <summary>
/// Forward-only cursor over one JSON object on a JSONL line, used by generated binders.
/// </summary>
/// <remarks>
/// The cursor only accepts input that <see cref="Utf8JsonReader"/> accepts too, with the same result. Every
/// <c>Try</c> method returns <see langword="false"/> for anything else, and the caller then binds the line again with
/// <see cref="Utf8JsonReader"/>, which reports errors and handles the unusual cases. This type supports generated code
/// and is not meant to be used directly.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
[StructLayout(LayoutKind.Auto)]
public ref partial struct JsonlLineCursor
{
    // The skipped value sits inside the record object, which already uses one of the 64 levels Utf8JsonReader allows.
    private const int MAX_NESTED_DEPTH = 63;

    private readonly ReadOnlySpan<byte> line;
    private int position;
    private bool started;
    private int depth;

    /// <summary>Creates a cursor at the start of a line.</summary>
    /// <param name="line">The UTF-8 encoded JSON line.</param>
    public JsonlLineCursor(ReadOnlySpan<byte> line)
    {
        this.line = line;
    }

    /// <summary>Gets whether the closing brace was read and only whitespace followed it.</summary>
    public bool IsComplete { get; private set; }

    /// <summary>Gets whether the next value starts like a JSON number.</summary>
    public bool IsAtNumber
    {
        get
        {
            SkipWhitespace();
            return (uint)position < (uint)line.Length && (line[position] == (byte)'-' || IsDigit(line[position]));
        }
    }

    /// <summary>Consumes the exact bytes of an expected separator, property name and colon.</summary>
    /// <param name="token">The expected bytes, such as <c>,"Name":</c>.</param>
    /// <returns><see langword="true"/> when the bytes were next on the line.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadToken(ReadOnlySpan<byte> token)
    {
        if (!line[position..].StartsWith(token))
            return false;
        position += token.Length;
        started = true;
        return true;
    }

    /// <summary>Reads a closing brace that ends the line, which saves most lines the more general <see cref="TryReadName"/>.</summary>
    /// <returns><see langword="true"/> when the object and the line are complete.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadEnd()
    {
        if (!started || position != line.Length - 1 || line[position] != (byte)'}')
            return false;
        position++;
        IsComplete = true;
        return true;
    }

    /// <summary>Reads the next property name and its colon.</summary>
    /// <param name="name">The unescaped UTF-8 name.</param>
    /// <returns><see langword="false"/> at the end of the object (see <see cref="IsComplete"/>) or on unusual input.</returns>
    public bool TryReadName(out ReadOnlySpan<byte> name)
    {
        name = default;
        SkipWhitespace();
        if (!started)
        {
            if (!TryReadByte((byte)'{'))
                return false;
            started = true;
            SkipWhitespace();
            if (TryReadByte((byte)'}'))
                return Complete();
        }
        else
        {
            if (TryReadByte((byte)'}'))
                return Complete();
            if (!TryReadByte((byte)','))
                return false;
            SkipWhitespace();
        }

        if (!TryReadByte((byte)'"') || !TryFindStringEnd(position, out int end, out bool hasEscapes, out _) || hasEscapes)
            return false;
        name = line[position..end];
        position = end + 1;
        SkipWhitespace();
        return TryReadByte((byte)':');
    }

    /// <summary>Consumes a <c>null</c> literal.</summary>
    /// <returns><see langword="true"/> when the next value was <c>null</c>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadNull()
    {
        if ((uint)position >= (uint)line.Length || line[position] is not ((byte)'n' or <= (byte)' '))
            return false;
        SkipWhitespace();
        return TryReadToken("null"u8);
    }

    /// <summary>Reads <c>true</c> or <c>false</c>.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when the next value was a boolean.</returns>
    public bool TryReadBoolean(out bool value)
    {
        SkipWhitespace();
        value = TryReadToken("true"u8);
        return value || TryReadToken("false"u8);
    }

    /// <summary>Reads a string or <c>null</c>.</summary>
    /// <param name="value">The unescaped value.</param>
    /// <returns><see langword="true"/> when the next value was a valid string or <c>null</c>.</returns>
    public bool TryReadString(out string? value)
    {
        value = null;
        if (!TryReadStringBytes(out ReadOnlySpan<byte> bytes, out bool hasEscapes, out bool isAscii))
            return TryReadNull();

        if (hasEscapes)
            return TryUnescape(bytes, out value);
        if (isAscii)
        {
            value = Encoding.Latin1.GetString(bytes);
            return true;
        }
        if (!Utf8.IsValid(bytes))
            return false;
        value = Encoding.UTF8.GetString(bytes);
        return true;
    }

    /// <summary>Skips the next value, including nested objects and arrays.</summary>
    /// <returns><see langword="true"/> when the value was valid JSON.</returns>
    public bool TrySkipValue()
    {
        SkipWhitespace();
        if ((uint)position >= (uint)line.Length)
            return false;
        return line[position] switch
        {
            // Utf8JsonReader checks escape sequences even in values that are skipped.
            (byte)'"' => TryReadStringBytes(out _, out bool hasEscapes, out _) && !hasEscapes,
            (byte)'t' or (byte)'f' => TryReadBoolean(out _),
            (byte)'n' => TryReadNull(),
            (byte)'{' or (byte)'[' => TrySkipContainer(),
            _ => TryReadNumberBytes(out _, out _)
        };
    }

    /// <summary>Creates a reader positioned on the next value. Pass it to <see cref="Advance"/> after reading the value.</summary>
    /// <param name="reader">The reader, already on the first token of the value.</param>
    /// <returns><see langword="true"/> when a value follows.</returns>
    public bool TryCreateReader(out Utf8JsonReader reader)
    {
        reader = default;
        SkipWhitespace();
        if ((uint)position >= (uint)line.Length)
            return false;

        int start = position;
        int end = line.Length;
        if (line[position] is not ((byte)'{' or (byte)'['))
        {
            // Utf8JsonReader rejects a scalar with anything after it, so it gets only the value itself.
            bool scanned = line[position] switch
            {
                (byte)'"' => TryReadStringBytes(out _, out _, out _),
                (byte)'t' or (byte)'f' => TryReadBoolean(out _),
                (byte)'n' => TryReadNull(),
                _ => TryReadNumberBytes(out _, out _)
            };
            if (!scanned)
                return false;
            end = position;
            position = start;
        }

        reader = new Utf8JsonReader(line[start..end], new JsonReaderOptions { MaxDepth = MAX_NESTED_DEPTH - depth });
        return reader.Read();
    }

    /// <summary>Moves past the value that a reader from <see cref="TryCreateReader"/> has read.</summary>
    /// <param name="reader">The reader, on the last token of the value.</param>
    public void Advance(scoped in Utf8JsonReader reader) => position += (int)reader.BytesConsumed;

    /// <summary>Gets whether <see cref="TryReadName"/> stopped because the object ended.</summary>
    internal bool IsObjectEnd { get; private set; }

    /// <summary>Compares part of a constant token with the bytes that follow. Needs eight bytes, or says no.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly bool IsNext(long expected, long mask, int offset)
    {
        int start = position + offset;
        return start <= line.Length - sizeof(long)
            && (Unsafe.ReadUnaligned<long>(ref Unsafe.Add(ref MemoryMarshal.GetReference(line), start)) & mask) == expected;
    }

    /// <summary>Moves past a token that <see cref="IsNext"/> has found.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SkipToken(int length)
    {
        position += length;
        started = true;
    }

    /// <summary>Prepares for an object or array inside the current one.</summary>
    /// <returns><see langword="false"/> when the nesting is too deep.</returns>
    internal bool TryEnterContainer()
    {
        started = false;
        IsObjectEnd = false;
        return ++depth < MAX_NESTED_DEPTH;
    }

    /// <summary>Returns to the object or array around the one that has ended.</summary>
    internal void LeaveContainer()
    {
        started = true;
        IsObjectEnd = false;
        depth--;
    }

    /// <summary>Reads the next property name as a dictionary key.</summary>
    /// <returns><see langword="false"/> at the end of the object (see <see cref="IsObjectEnd"/>) or on unusual input.</returns>
    internal bool TryReadKey([NotNullWhen(true)] out string? key)
    {
        key = null;
        if (!TryReadName(out ReadOnlySpan<byte> name) || !Utf8.IsValid(name))
            return false;
        key = Encoding.UTF8.GetString(name);
        return true;
    }

    /// <summary>Reads a string without escape sequences that is not decoded.</summary>
    internal bool TryReadPlainText(out ReadOnlySpan<byte> bytes)
        => TryReadStringBytes(out bytes, out bool hasEscapes, out bool isAscii) && !hasEscapes && isAscii;

    /// <summary>Moves to the next element of an array entered with <see cref="TryEnterContainer"/>.</summary>
    /// <param name="hasElement">Whether an element follows. If not, the closing bracket was read.</param>
    /// <returns><see langword="false"/> on unusual input.</returns>
    internal bool TryReadElement(out bool hasElement)
    {
        SkipWhitespace();
        bool isFirst = !started;
        hasElement = false;
        if (isFirst)
        {
            if (!TryReadByte((byte)'['))
                return false;
            started = true;
            SkipWhitespace();
        }
        if (TryReadByte((byte)']'))
            return true;
        hasElement = isFirst || TryReadByte((byte)',');
        return hasElement;
    }

    private bool Complete()
    {
        IsObjectEnd = true;
        SkipWhitespace();
        IsComplete = position == line.Length;
        return false;
    }

    private bool TrySkipContainer()
    {
        var reader = new Utf8JsonReader(line[position..], new JsonReaderOptions { MaxDepth = MAX_NESTED_DEPTH - depth });
        try
        {
            if (!reader.Read() || !reader.TrySkip())
                return false;
        }
        catch (JsonException)
        {
            return false;
        }
        position += (int)reader.BytesConsumed;
        return true;
    }

    private static bool TryUnescape(ReadOnlySpan<byte> bytes, out string? value)
    {
        value = null;
        var reader = new Utf8JsonReader(IncludeQuotes(bytes));
        try
        {
            if (!reader.Read())
                return false;
            value = reader.GetString();
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Widens string content by the quotes on both sides, which <see cref="TryReadStringBytes"/> has checked.</summary>
    private static ReadOnlySpan<byte> IncludeQuotes(ReadOnlySpan<byte> bytes)
        => MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Subtract(ref MemoryMarshal.GetReference(bytes), 1), bytes.Length + 2);

    /// <summary>Reads a quoted string and returns the bytes between the quotes, still escaped.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryReadStringBytes(out ReadOnlySpan<byte> bytes, out bool hasEscapes, out bool isAscii)
    {
        SkipWhitespace();
        if ((uint)position < (uint)line.Length && line[position] == (byte)'"'
            && TryFindStringEnd(position + 1, out int end, out hasEscapes, out isAscii))
        {
            bytes = line[(position + 1)..end];
            position = end + 1;
            return true;
        }
        bytes = default;
        hasEscapes = isAscii = false;
        return false;
    }

    /// <summary>Finds the closing quote. Fails on unescaped control characters and on a missing quote.</summary>
    private readonly bool TryFindStringEnd(int start, out int end, out bool hasEscapes, out bool isAscii)
    {
        hasEscapes = false;
        isAscii = true;
        ref byte first = ref MemoryMarshal.GetReference(line);
        int i = start;
        while (i <= line.Length - Vector128<byte>.Count)
        {
            Vector128<byte> chunk = Vector128.LoadUnsafe(ref first, (nuint)i);
            Vector128<byte> quotes = Vector128.Equals(chunk, Vector128.Create((byte)'"'));
            // As signed bytes, everything below the space is a control character or not ASCII.
            Vector128<byte> stops = quotes
                | Vector128.Equals(chunk, Vector128.Create((byte)'\\'))
                | Vector128.LessThan(chunk.AsSByte(), Vector128.Create((sbyte)' ')).AsByte();
            uint mask = stops.ExtractMostSignificantBits();
            if (mask == 0)
            {
                i += Vector128<byte>.Count;
                continue;
            }

            i += int.TrailingZeroCount((int)mask);
            byte stop = Unsafe.Add(ref first, i);
            if (stop == (byte)'"')
            {
                end = i;
                return true;
            }
            if (!TryStepOver(stop, ref i, ref hasEscapes, ref isAscii))
            {
                end = 0;
                return false;
            }
        }

        while (i < line.Length)
        {
            byte current = line[i];
            if (current == (byte)'"')
            {
                end = i;
                return true;
            }
            if (current is >= (byte)' ' and < 0x80 and not (byte)'\\')
                i++;
            else if (!TryStepOver(current, ref i, ref hasEscapes, ref isAscii))
                break;
        }
        end = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool TryStepOver(byte stop, ref int i, ref bool hasEscapes, ref bool isAscii)
    {
        if (stop == (byte)'\\')
        {
            hasEscapes = true;
            i += 2;
            return true;
        }
        if (stop < ' ')
            return false;

        // Text such as Chinese has long runs of these bytes, so leave the vector loop only once per run.
        isAscii = false;
        do i++;
        while (i < line.Length && line[i] >= 0x80);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryReadByte(byte expected)
    {
        if ((uint)position >= (uint)line.Length || line[position] != expected)
            return false;
        position++;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SkipWhitespace()
    {
        if ((uint)position < (uint)line.Length && line[position] <= ' ')
            SkipWhitespaceRun();
    }

    private void SkipWhitespaceRun()
    {
        while ((uint)position < (uint)line.Length
               && line[position] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            position++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDigit(byte value) => (uint)(value - '0') <= 9;
}
