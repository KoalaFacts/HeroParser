using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Unicode;
using HeroParser.FixedWidths.Records.Binding;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Mapping;

namespace HeroParser.FixedWidths.Mapping;

/// <summary>
/// Lightweight inline mapping wrapper that builds <see cref="FixedWidthRecordDescriptor{T}"/> directly,
/// avoiding the <c>class</c> constraint on <see cref="FixedWidthMap{T}"/>.
/// </summary>
[RequiresUnreferencedCode("Inline mapping uses reflection and expression compilation.")]
[RequiresDynamicCode("Inline mapping uses expression compilation.")]
internal sealed class InlineFixedWidthMapWrapper<T> : IFixedWidthReadMapSource<T> where T : new()
{
    private readonly List<MappedEntry> entries = [];

    /// <summary>
    /// Gets whether any entry has a configured header name for validation.
    /// </summary>
    internal bool HasHeaderNames => entries.Exists(e => e.Builder.HeaderName is not null);

    public void Map<TProperty>(Expression<Func<T, TProperty>> property, Action<FixedWidthFieldBuilder>? configure)
    {
        var propertyInfo = ExtractPropertyInfo(property);

        if (entries.Exists(e => e.Name == propertyInfo.Name))
            throw new InvalidOperationException($"Property '{propertyInfo.Name}' has already been mapped.");

        var builder = new FixedWidthFieldBuilder();
        configure?.Invoke(builder);

        var setter = CreateSetter<TProperty>(propertyInfo);
        var byteSetter = CreateByteSetter<TProperty>(propertyInfo);
        entries.Add(new MappedEntry(propertyInfo.Name, builder, setter, byteSetter));
    }

    public FixedWidthRecordDescriptor<T> BuildReadDescriptor()
        => BuildReadDescriptor(headerRow: null, caseSensitive: false);

    /// <summary>
    /// Builds a read descriptor, optionally validating field header names against the provided header row text.
    /// </summary>
    /// <param name="headerRow">The raw header row text, or null to skip header validation.</param>
    /// <param name="caseSensitive">Whether header name comparison is case-sensitive.</param>
    internal FixedWidthRecordDescriptor<T> BuildReadDescriptor(string? headerRow, bool caseSensitive)
        => BuildReadDescriptorCore(headerRow, headerBytes: default, headerSequence: default, useHeaderSequence: false, headerEncoding: null, caseSensitive);

    /// <summary>
    /// Builds a read descriptor, validating field header names directly against the borrowed header sequence.
    /// Uses byte offsets for UTF-8 (matching <see cref="FixedWidthRecordBinder{T}"/>) and decoded character offsets otherwise.
    /// </summary>
    /// <param name="headerSequence">The raw encoded header row sequence.</param>
    /// <param name="encoding">The source encoding.</param>
    /// <param name="caseSensitive">Whether header name comparison is case-sensitive.</param>
    internal FixedWidthRecordDescriptor<T> BuildReadDescriptor(
        ReadOnlySequence<byte> headerSequence,
        Encoding encoding,
        bool caseSensitive)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        if (!Utf8SpanParser.IsUtf8Encoding(encoding))
        {
            if (headerSequence.IsEmpty)
            {
                return BuildReadDescriptor(string.Empty, caseSensitive);
            }

            if (headerSequence.IsSingleSegment)
            {
                return BuildReadDescriptor(encoding.GetString(headerSequence.FirstSpan), caseSensitive);
            }

            int byteLength = checked((int)headerSequence.Length);
            byte[] rented = ArrayPool<byte>.Shared.Rent(byteLength);
            try
            {
                headerSequence.CopyTo(rented);
                return BuildReadDescriptor(encoding.GetString(rented.AsSpan(0, byteLength)), caseSensitive);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: false);
            }
        }

        if (!Utf8SpanParser.SupportsDirectUtf8Bytes(encoding) && !headerSequence.IsEmpty)
        {
            if (headerSequence.IsSingleSegment)
            {
                if (!Utf8.IsValid(headerSequence.FirstSpan))
                {
                    _ = encoding.GetCharCount(headerSequence.FirstSpan);
                }
            }
            else
            {
                int byteLength = checked((int)headerSequence.Length);
                byte[] rented = ArrayPool<byte>.Shared.Rent(byteLength);
                try
                {
                    headerSequence.CopyTo(rented);
                    ReadOnlySpan<byte> fullHeader = rented.AsSpan(0, byteLength);
                    if (!Utf8.IsValid(fullHeader))
                    {
                        _ = encoding.GetCharCount(fullHeader);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                }
            }
        }

        if (headerSequence.IsSingleSegment)
        {
            return BuildReadDescriptorCore(
                headerRow: null,
                headerSequence.FirstSpan,
                headerSequence: default,
                useHeaderSequence: false,
                encoding,
                caseSensitive);
        }

        return BuildReadDescriptorCore(
            headerRow: null,
            headerBytes: default,
            headerSequence,
            useHeaderSequence: true,
            encoding,
            caseSensitive);
    }

    private FixedWidthRecordDescriptor<T> BuildReadDescriptorCore(
        string? headerRow,
        ReadOnlySpan<byte> headerBytes,
        ReadOnlySequence<byte> headerSequence,
        bool useHeaderSequence,
        Encoding? headerEncoding,
        bool caseSensitive)
    {
        var descriptors = new FixedWidthPropertyDescriptor<T>[entries.Count];

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var b = entry.Builder;

            var start = b.StartPosition ?? throw new InvalidOperationException(
                $"Property '{entry.Name}' must have a Start position configured.");
            var length = b.ResolvedFieldLength ?? throw new InvalidOperationException(
                $"Property '{entry.Name}' must have a Length or End configured.");
            var padChar = b.FieldPadChar ?? ' ';
            var alignment = b.FieldAlignment ?? FieldAlignment.Left;

            // Validate header name against the actual header row when requested
            if (b.HeaderName is not null)
            {
                string? actualHeader = headerRow is not null
                    ? ExtractHeaderValue(headerRow, start, length, padChar, alignment)
                    : headerEncoding is not null
                        ? useHeaderSequence
                            ? ExtractHeaderValue(headerSequence, headerEncoding, start, length, padChar, alignment)
                            : ExtractHeaderValue(headerBytes, headerEncoding, start, length, padChar, alignment)
                        : null;

                if (actualHeader is not null)
                {
                    var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                    if (!actualHeader.Equals(b.HeaderName, comparison))
                    {
                        throw new InvalidOperationException(
                            $"Header mismatch for property '{entry.Name}': expected '{b.HeaderName}' but found '{actualHeader}'.");
                    }
                }
            }

            descriptors[i] = new FixedWidthPropertyDescriptor<T>(
                entry.Name,
                start,
                length,
                padChar,
                alignment,
                entry.Setter,
                isNotNull: false,
                validation: null,
                entry.ByteSetter);
        }

        return new FixedWidthRecordDescriptor<T>(descriptors, static () => new T());
    }

    private static string ExtractHeaderValue(string headerRow, int start, int length, char padChar, FieldAlignment alignment)
    {
        // If the header row is shorter than the field start, the field is absent — return empty
        if (start >= headerRow.Length || length <= 0)
            return string.Empty;

        var sliceLength = Math.Min(length, headerRow.Length - start);
        return TrimPadding(headerRow.AsSpan(start, sliceLength), padChar, alignment);
    }

    private static string ExtractHeaderValue(
        ReadOnlySpan<byte> headerBytes,
        Encoding encoding,
        int start,
        int length,
        char padChar,
        FieldAlignment alignment)
    {
        if (start >= headerBytes.Length || length <= 0)
            return string.Empty;

        var sliceLength = Math.Min(length, headerBytes.Length - start);
        var decoded = encoding.GetString(headerBytes.Slice(start, sliceLength));
        return TrimPadding(decoded.AsSpan(), padChar, alignment);
    }

    private static string ExtractHeaderValue(
        ReadOnlySequence<byte> headerSequence,
        Encoding encoding,
        int start,
        int length,
        char padChar,
        FieldAlignment alignment)
    {
        if (start >= headerSequence.Length || length <= 0)
            return string.Empty;

        int sliceLength = (int)Math.Min(length, headerSequence.Length - start);
        ReadOnlySequence<byte> slice = headerSequence.Slice(start, sliceLength);
        if (slice.IsSingleSegment)
        {
            return TrimPadding(encoding.GetString(slice.FirstSpan).AsSpan(), padChar, alignment);
        }

        if (sliceLength <= 256)
        {
            Span<byte> stackBuffer = stackalloc byte[sliceLength];
            slice.CopyTo(stackBuffer);
            return TrimPadding(encoding.GetString(stackBuffer).AsSpan(), padChar, alignment);
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(sliceLength);
        try
        {
            slice.CopyTo(rented);
            return TrimPadding(encoding.GetString(rented.AsSpan(0, sliceLength)).AsSpan(), padChar, alignment);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: false);
        }
    }

    private static string TrimPadding(ReadOnlySpan<char> raw, char padChar, FieldAlignment alignment)
    {
        return alignment switch
        {
            FieldAlignment.Right => raw.TrimStart(padChar).ToString(),
            FieldAlignment.Left => raw.TrimEnd(padChar).ToString(),
            FieldAlignment.Center => raw.Trim(padChar).ToString(),
            FieldAlignment.None => raw.ToString(),
            _ => raw.TrimEnd(padChar).ToString()
        };
    }

    private static PropertyInfo ExtractPropertyInfo<TProperty>(Expression<Func<T, TProperty>> expression)
    {
        if (expression.Body is MemberExpression { Member: PropertyInfo propertyInfo })
            return propertyInfo;

        if (expression.Body is UnaryExpression { Operand: MemberExpression { Member: PropertyInfo innerProp } })
            return innerProp;

        throw new ArgumentException("Expression must select a property.", nameof(expression));
    }

    private static FixedWidthPropertySetter<T> CreateSetter<TProperty>(PropertyInfo propertyInfo)
    {
        var instanceParam = Expression.Parameter(typeof(T), "instance");
        var valueParam = Expression.Parameter(typeof(TProperty), "value");
        var propertyAccess = Expression.Property(instanceParam, propertyInfo);
        var assign = Expression.Assign(propertyAccess, valueParam);
        var compiled = Expression.Lambda<Action<T, TProperty>>(assign, instanceParam, valueParam).Compile();

        var parse = new SpanParserFactory().GetParser<TProperty>();

        void Setter(ref T instance, ReadOnlySpan<char> value, CultureInfo culture)
        {
            var parsed = parse(value, culture);
            compiled(instance, parsed);
        }

        return Setter;
    }

    private static FixedWidthBytePropertySetter<T> CreateByteSetter<TProperty>(PropertyInfo propertyInfo)
    {
        var instanceParam = Expression.Parameter(typeof(T), "instance");
        var valueParam = Expression.Parameter(typeof(TProperty), "value");
        var propertyAccess = Expression.Property(instanceParam, propertyInfo);
        var assign = Expression.Assign(propertyAccess, valueParam);
        var compiled = Expression.Lambda<Action<T, TProperty>>(assign, instanceParam, valueParam).Compile();

        var parse = new Utf8SpanParserFactory().GetParser<TProperty>();

        void Setter(ref T instance, ReadOnlySpan<byte> value, CultureInfo culture)
        {
            var parsed = parse(value, culture);
            compiled(instance, parsed);
        }

        return Setter;
    }

    private sealed class MappedEntry(
        string name,
        FixedWidthFieldBuilder builder,
        FixedWidthPropertySetter<T> setter,
        FixedWidthBytePropertySetter<T> byteSetter)
    {
        public string Name { get; } = name;
        public FixedWidthFieldBuilder Builder { get; } = builder;
        public FixedWidthPropertySetter<T> Setter { get; } = setter;
        public FixedWidthBytePropertySetter<T> ByteSetter { get; } = byteSetter;
    }
}
