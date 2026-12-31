using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Rows;

/// <summary>
/// Represents a single CSV row backed by the original span data.
/// </summary>
/// <typeparam name="T">The element type: <see cref="char"/> for UTF-16 or <see cref="byte"/> for UTF-8.</typeparam>
/// <remarks>
/// <para>
/// Thread-Safety: This is a ref struct that wraps stack-allocated or pooled memory and cannot be
/// shared across threads. Each reader should be used on a single thread. Use <see cref="Clone"/>
/// or <see cref="ToImmutable"/> to create owned copies if you need to store rows beyond the enumeration scope.
/// </para>
/// <para>
/// Uses Ends-only storage: columnEnds[0] = -1, columnEnds[1..N] = column end positions.
/// Column start = columnEnds[index] + 1, length = columnEnds[index+1] - columnEnds[index] - 1.
/// </para>
/// </remarks>
public readonly ref struct CsvRow<T> where T : unmanaged, IEquatable<T>
{
    private readonly ReadOnlySpan<T> line;
    private readonly int columnCount;
    private readonly ReadOnlySpan<int> columnEnds;
    private readonly int lineNumber;
    private readonly int sourceLineNumber;
    private readonly bool trimFields;
    // Offset subtracted from every entry in columnEnds to make it relative to `line`. Zero for the
    // per-row parser (row-relative ends); the row start for scan-ahead batches (absolute ends).
    private readonly int baseOffset;
    private readonly CsvReadOptions? parserOptions;
    // True when the line is known to hold no quote or escape character, so its fields need no decoding.
    private readonly bool isPlain;
    // Set only for rows without parser options, which come from other formats.
    private readonly CsvRowStrings? strings;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvRow(
        ReadOnlySpan<T> line,
        ReadOnlySpan<int> columnEndsBuffer,
        int columnCount,
        int lineNumber,
        int sourceLineNumber,
        bool trimFields = false,
        int baseOffset = 0,
        CsvReadOptions? parserOptions = null,
        bool isPlain = false,
        CsvRowStrings? strings = null)
    {
        this.line = line;
        this.columnCount = columnCount;
        this.lineNumber = lineNumber;
        this.sourceLineNumber = sourceLineNumber;
        this.trimFields = trimFields;
        this.baseOffset = baseOffset;
        this.parserOptions = parserOptions;
        this.isPlain = isPlain;
        this.strings = strings;
        // columnEnds has columnCount + 1 entries (including the leading sentinel)
        columnEnds = columnEndsBuffer.Length == columnCount + 1
            ? columnEndsBuffer
            : columnEndsBuffer[..(columnCount + 1)];
    }

    /// <summary>Gets the number of parsed columns in the row.</summary>
    public int ColumnCount => columnCount;

    internal ReadOnlySpan<T> Line => line;

    internal CsvReadOptions? ParserOptions => parserOptions;

    /// <summary>Gets a logical field value using this row's CSV quote and escape settings.</summary>
    /// <param name="index">Zero-based column index.</param>
    /// <returns>A column with CSV quoting and escaping removed, without trimming quoted content.</returns>
    /// <remarks>
    /// Surrounding quotes are removed without allocating. Fields requiring unescaping allocate
    /// backing storage; use <see cref="GetValueString"/> when a string is needed instead.
    /// The indexer continues to expose raw CSV fields.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CsvColumn<T> GetValue(int index)
    {
        var column = this[index];
        if (isPlain || parserOptions is null)
            return column;

        return DecodeValue(index, column);
    }

    // The rare parts below stay out of the callers, which clear their whole stack frame on every call.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private CsvColumn<T> DecodeValue(int index, CsvColumn<T> column)
    {
        var options = parserOptions!;
        var span = column.Span;
        T quote = FromChar(options.Quote);
        if (options.EnableQuotedFields)
            span = column.Unquote(quote);

        T escape = options.EscapeCharacter is char escapeChar ? FromChar(escapeChar) : default;
        bool hasSpecialCharacters = (options.EscapeCharacter.HasValue && span.Contains(escape)) ||
            (options.EnableQuotedFields && span.Contains(quote));
        return hasSpecialCharacters ? UnescapeValue(index, span, quote, escape) : new CsvColumn<T>(span);
    }

    /// <summary>
    /// Returns this row prepared for reading most of its fields: one search of the whole line replaces
    /// the search that each field would otherwise need.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvRow<T> ForBinding()
    {
        if (isPlain || parserOptions is null ||
            (parserOptions.EnableQuotedFields && line.Contains(FromChar(parserOptions.Quote))) ||
            (parserOptions.EscapeCharacter is char escape && line.Contains(FromChar(escape))))
        {
            return this;
        }

        return new CsvRow<T>(line, columnEnds, columnCount, lineNumber, sourceLineNumber, trimFields, baseOffset, parserOptions, isPlain: true);
    }

    private CsvColumn<T> UnescapeValue(int index, ReadOnlySpan<T> span, T quote, T escape)
    {
        var options = parserOptions!;
        bool needsUnescape = false;
        for (int i = 0; i + 1 < span.Length; i++)
        {
            if ((options.EscapeCharacter.HasValue && span[i].Equals(escape)) ||
                (options.EnableQuotedFields && span[i].Equals(quote) && span[i + 1].Equals(quote)))
            {
                needsUnescape = true;
                break;
            }
        }
        if (!needsUnescape)
            return new CsvColumn<T>(span);

        string value = GetValueString(index);
        if (typeof(T) == typeof(char))
        {
            var chars = value.AsSpan();
            return new CsvColumn<T>(MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<char, T>(ref MemoryMarshal.GetReference(chars)), chars.Length));
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        return new CsvColumn<T>(MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<byte, T>(ref MemoryMarshal.GetArrayDataReference(bytes)), bytes.Length));
    }

    /// <summary>Decodes a logical field using this row's CSV quote and escape settings.</summary>
    /// <param name="index">Zero-based column index.</param>
    /// <returns>An owned string with CSV quoting and escaping removed.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetValueString(int index)
    {
        var column = this[index];
        if (isPlain)
            return column.ToString();
        if (parserOptions is null)
            return strings?.Get(index) ?? column.ToString();

        return DecodeValueString(column.Span);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string DecodeValueString(ReadOnlySpan<T> span)
    {
        var parserOptions = this.parserOptions!;
        if (typeof(T) == typeof(byte))
        {
            var bytes = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(span)), span.Length);
            return new CsvPipeColumnText((byte)parserOptions.Quote,
                parserOptions.EscapeCharacter is char escape ? (byte)escape : null, parserOptions.EnableQuotedFields).Decode(bytes);
        }
        if (typeof(T) == typeof(char))
        {
            var chars = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<T, char>(ref MemoryMarshal.GetReference(span)), span.Length);
            return new CsvPipeColumnText(parserOptions.Quote, parserOptions.EscapeCharacter, parserOptions.EnableQuotedFields).Decode(chars);
        }
        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }

    [DoesNotReturn]
    private void ThrowColumnOutOfRange(int index) => throw new IndexOutOfRangeException(
        $"Column index {index} is out of range. Column count is {columnCount}.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T FromChar(char value)
    {
        if (typeof(T) == typeof(char))
            return Unsafe.As<char, T>(ref value);
        if (typeof(T) == typeof(byte))
        {
            byte ascii = (byte)value;
            return Unsafe.As<byte, T>(ref ascii);
        }
        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }


    /// <summary>
    /// Gets the 1-based logical row number in the CSV data.
    /// </summary>
    /// <remarks>
    /// This represents the ordinal position of the row in the data (1st row, 2nd row, etc.).
    /// For multi-line quoted fields, this counts the entire field as one row.
    /// Use <see cref="SourceLineNumber"/> for the physical line number in the source file.
    /// </remarks>
    public int LineNumber => lineNumber;

    /// <summary>
    /// Gets the 1-based source line number where this row starts in the original CSV file.
    /// </summary>
    /// <remarks>
    /// This is the physical line number in the source file where the row begins.
    /// For rows with multi-line quoted fields, this points to the line where the row starts,
    /// not where it ends. This is useful for debugging, error reporting, and logging.
    /// </remarks>
    public int SourceLineNumber => sourceLineNumber;

    /// <summary>Gets a column by zero-based index.</summary>
    /// <param name="index">Zero-based column index.</param>
    /// <returns>A <see cref="CsvColumn{T}"/> pointing at the requested column.</returns>
    /// <exception cref="IndexOutOfRangeException">Thrown when <paramref name="index"/> falls outside <see cref="ColumnCount"/>.</exception>
    public CsvColumn<T> this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)columnCount)
                ThrowColumnOutOfRange(index);

            // compute start and length from ends
            var start = columnEnds[index] + 1 - baseOffset;
            var end = columnEnds[index + 1] - baseOffset;

            if (trimFields)
            {
                // Apply trimming at read time
                (start, end) = TrimBounds(start, end);
            }

            var length = end - start;
            return new CsvColumn<T>(line.Slice(start, length));
        }
    }

    /// <summary>
    /// Fast path for single-char discriminator lookup. Gets the first character and length of a column
    /// without creating a CsvColumn struct. Returns false if index is out of bounds.
    /// </summary>
    /// <remarks>
    /// Internal method optimized for multi-schema parsing where we need to quickly check
    /// single-character discriminators (like H/D/T in banking formats).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetColumnFirstChar(int index, out int firstChar, out int length)
    {
        if ((uint)index >= (uint)columnCount)
        {
            firstChar = 0;
            length = 0;
            return false;
        }

        var start = columnEnds[index] + 1 - baseOffset;
        var end = columnEnds[index + 1] - baseOffset;

        if (trimFields)
        {
            (start, end) = TrimBounds(start, end);
        }

        length = end - start;
        if (length == 0)
        {
            firstChar = 0;
            return true;
        }

        // Get first character directly - JIT eliminates dead branch
        firstChar = typeof(T) == typeof(char)
            ? Unsafe.As<T, char>(ref Unsafe.AsRef(in line[start]))
            : Unsafe.As<T, byte>(ref Unsafe.AsRef(in line[start]));
        return true;
    }

    /// <summary>
    /// Fast path for multi-char discriminator lookup. Gets the column span directly
    /// without creating a CsvColumn struct. Returns false if index is out of bounds.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetColumnSpan(int index, out ReadOnlySpan<T> span)
    {
        if ((uint)index >= (uint)columnCount)
        {
            span = default;
            return false;
        }

        var start = columnEnds[index] + 1 - baseOffset;
        var end = columnEnds[index + 1] - baseOffset;

        if (trimFields)
        {
            (start, end) = TrimBounds(start, end);
        }

        span = line[start..end];
        return true;
    }

    /// <summary>
    /// Gets the string value of a column at the specified index.
    /// </summary>
    /// <param name="index">Zero-based column index.</param>
    /// <returns>The string value of the column.</returns>
    /// <exception cref="IndexOutOfRangeException">Thrown when <paramref name="index"/> falls outside <see cref="ColumnCount"/>.</exception>
    /// <remarks>
    /// For UTF-8 data (<typeparamref name="T"/> = <see cref="byte"/>), this method decodes the bytes
    /// to a string using UTF-8 encoding. For UTF-16 data (<typeparamref name="T"/> = <see cref="char"/>),
    /// this creates a new string from the character span.
    ///
    /// This method is designed for lazy string materialization - call it only when you need
    /// the string value, rather than converting all columns upfront.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetString(int index)
    {
        if ((uint)index >= (uint)columnCount)
            ThrowColumnOutOfRange(index);

        var start = columnEnds[index] + 1 - baseOffset;
        var end = columnEnds[index + 1] - baseOffset;

        if (trimFields)
        {
            (start, end) = TrimBounds(start, end);
        }

        var length = end - start;
        var slice = line.Slice(start, length);

        if (typeof(T) == typeof(char))
        {
            var chars = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<T, char>(ref MemoryMarshal.GetReference(slice)), length);
            return new string(chars);
        }

        if (typeof(T) == typeof(byte))
        {
            var bytes = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(slice)), length);
            return Encoding.UTF8.GetString(bytes);
        }

        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }

    /// <summary>Materializes the row into a string array by copying the underlying data.</summary>
    public string[] ToStringArray()
    {
        var result = new string[columnCount];
        for (int i = 0; i < columnCount; i++)
        {
            // compute start and length from ends
            var start = columnEnds[i] + 1 - baseOffset;
            var end = columnEnds[i + 1] - baseOffset;

            if (trimFields)
            {
                (start, end) = TrimBounds(start, end);
            }

            var length = end - start;
            var slice = line.Slice(start, length);

            if (typeof(T) == typeof(char))
            {
                var chars = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, char>(ref MemoryMarshal.GetReference(slice)), length);
                result[i] = new string(chars);
            }
            else if (typeof(T) == typeof(byte))
            {
                var bytes = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(slice)), length);
                result[i] = Encoding.UTF8.GetString(bytes);
            }
        }
        return result;
    }

    /// <summary>
    /// Trims leading and trailing whitespace from the specified bounds.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (int start, int end) TrimBounds(int start, int end)
    {
        if (typeof(T) == typeof(char))
        {
            return TrimBoundsChar(start, end);
        }
        if (typeof(T) == typeof(byte))
        {
            return TrimBoundsByte(start, end);
        }
        return (start, end);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (int start, int end) TrimBoundsChar(int start, int end)
    {
        var charLine = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<T, char>(ref MemoryMarshal.GetReference(line)), line.Length);

        char quote = parserOptions?.Quote ?? '"';
        const char space = ' ';
        const char tab = '\t';

        // Skip quoted fields (they start and end with quotes)
        if ((parserOptions?.EnableQuotedFields ?? true) && end - start >= 2 && charLine[start] == quote && charLine[end - 1] == quote)
        {
            return (start, end);
        }

        // Trim leading whitespace
        while (start < end && (charLine[start] == space || charLine[start] == tab))
        {
            start++;
        }

        // Trim trailing whitespace
        while (end > start && (charLine[end - 1] == space || charLine[end - 1] == tab))
        {
            end--;
        }

        return (start, end);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (int start, int end) TrimBoundsByte(int start, int end)
    {
        var byteLine = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(line)), line.Length);

        byte quote = (byte)(parserOptions?.Quote ?? '"');
        const byte space = (byte)' ';
        const byte tab = (byte)'\t';

        // Skip quoted fields (they start and end with quotes)
        if ((parserOptions?.EnableQuotedFields ?? true) && end - start >= 2 && byteLine[start] == quote && byteLine[end - 1] == quote)
        {
            return (start, end);
        }

        // Trim leading whitespace
        while (start < end && (byteLine[start] == space || byteLine[start] == tab))
        {
            start++;
        }

        // Trim trailing whitespace
        while (end > start && (byteLine[end - 1] == space || byteLine[end - 1] == tab))
        {
            end--;
        }

        return (start, end);
    }

    /// <summary>
    /// Creates an owned copy of the row data, solving the buffer ownership issue.
    /// </summary>
    /// <returns>A new <see cref="CsvRow{T}"/> with its own copy of the data.</returns>
    /// <remarks>
    /// This method allocates new memory and copies the row data, allowing the returned row
    /// to be used after the original buffer has been modified or disposed.
    /// </remarks>
    public CsvRow<T> Clone()
    {
        var newLine = line.ToArray();
        var newEnds = columnEnds.ToArray();
        return new CsvRow<T>(newLine, newEnds, columnCount, lineNumber, sourceLineNumber, trimFields, baseOffset, parserOptions, isPlain);
    }

    /// <summary>
    /// Creates an immutable copy of the row data, solving the buffer ownership issue.
    /// </summary>
    /// <returns>A new <see cref="CsvRow{T}"/> with its own copy of the data.</returns>
    /// <remarks>
    /// This is an alias for <see cref="Clone"/> that creates an owned copy of the row data.
    /// </remarks>
    public CsvRow<T> ToImmutable() => Clone();

    // All potentially dangerous characters for SIMD pre-scan
    private static readonly SearchValues<char> allDangerousChars = SearchValues.Create("=@\t\r-+");
    private static readonly SearchValues<byte> allDangerousBytes = SearchValues.Create("=@\t\r-+"u8);

    /// <summary>
    /// Checks if any column in the row starts with a potentially dangerous character
    /// that could trigger CSV injection (formula injection) in spreadsheet applications.
    /// </summary>
    /// <returns>True if any column starts with a dangerous character pattern.</returns>
    /// <remarks>
    /// This method uses SIMD-accelerated pre-scanning to quickly determine if any
    /// dangerous characters exist in the row, making the common case (safe data) very fast.
    /// Dangerous patterns: =, @, \t, \r, and -/+ followed by non-numeric characters.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasDangerousFields()
    {
        // For small column counts, direct iteration is faster than SIMD overhead
        if (columnCount <= 4)
        {
            for (int i = 0; i < columnCount; i++)
            {
                if (IsDangerousColumn(i))
                    return true;
            }
            return false;
        }

        // Fast path: SIMD pre-scan for any dangerous characters in the entire line
        // If no dangerous characters exist anywhere, we can return immediately
        bool hasDangerous;
        if (typeof(T) == typeof(char))
        {
            var charLine = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<T, char>(ref MemoryMarshal.GetReference(line)), line.Length);
            hasDangerous = charLine.ContainsAny(allDangerousChars);
        }
        else if (typeof(T) == typeof(byte))
        {
            var byteLine = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(line)), line.Length);
            hasDangerous = byteLine.ContainsAny(allDangerousBytes);
        }
        else
        {
            hasDangerous = true; // Unknown type, check each column
        }

        if (!hasDangerous)
            return false;

        // Slow path: Check each column's first character
        for (int i = 0; i < columnCount; i++)
        {
            if (IsDangerousColumn(i))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Checks if a specific column starts with a potentially dangerous character.
    /// </summary>
    /// <param name="index">Zero-based column index.</param>
    /// <returns>True if the column starts with a dangerous character pattern.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsDangerousColumn(int index)
    {
        // compute start and length from ends
        var start = columnEnds[index] + 1 - baseOffset;
        var end = columnEnds[index + 1] - baseOffset;

        if (trimFields)
        {
            (start, end) = TrimBounds(start, end);
        }

        var length = end - start;

        if (length == 0) return false;

        if (typeof(T) == typeof(char))
        {
            return IsDangerousColumnChar(start, length);
        }
        if (typeof(T) == typeof(byte))
        {
            return IsDangerousColumnByte(start, length);
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsDangerousColumnChar(int start, int length)
    {
        var charLine = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<T, char>(ref MemoryMarshal.GetReference(line)), line.Length);

        char first = charLine[start];

        // Switch enables jump table optimization for O(1) character dispatch
        switch (first)
        {
            case '=':
            case '@':
            case '\t':
            case '\r':
                return true;

            case '-':
            case '+':
                if (length == 1) return false;
                char second = charLine[start + 1];
                // Safe if followed by digit or decimal point (numbers, phone numbers)
                return !((uint)(second - '0') <= 9 || second == '.');

            default:
                return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsDangerousColumnByte(int start, int length)
    {
        var byteLine = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(line)), line.Length);

        byte first = byteLine[start];

        // Switch enables jump table optimization for O(1) character dispatch
        switch (first)
        {
            case (byte)'=':
            case (byte)'@':
            case (byte)'\t':
            case (byte)'\r':
                return true;

            case (byte)'-':
            case (byte)'+':
                if (length == 1) return false;
                byte second = byteLine[start + 1];
                // Safe if followed by digit or decimal point (numbers, phone numbers)
                return !((uint)(second - '0') <= 9 || second == '.');

            default:
                return false;
        }
    }
}
