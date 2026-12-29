using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Reading.Shared;

namespace HeroParser.SeparatedValues.Reading.Rows;

/// <summary>
/// Represents a CSV column backed by the original span data.
/// </summary>
/// <typeparam name="T">The element type: <see cref="char"/> for UTF-16 or <see cref="byte"/> for UTF-8.</typeparam>
/// <remarks>
/// <para>
/// Operations avoid allocations unless explicitly noted (e.g., <see cref="ToString"/>).
/// Uses typeof(T) specialization for optimal performance - JIT eliminates dead branches.
/// </para>
/// <para>
/// Thread-Safety: This is a ref struct that wraps stack-allocated or pooled memory and cannot be
/// shared across threads by design. Each instance is valid only within its original scope.
/// </para>
/// </remarks>
public readonly ref partial struct CsvColumn<T> where T : unmanaged, IEquatable<T>
{
    private readonly ReadOnlySpan<T> data;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CsvColumn(ReadOnlySpan<T> data)
    {
        this.data = data;
    }

    /// <summary>Gets the raw span that composes the column.</summary>
    public ReadOnlySpan<T> Span => data;

    /// <summary>Gets the column length in elements.</summary>
    public int Length => data.Length;

    /// <summary>Gets a value indicating whether the column is empty.</summary>
    public bool IsEmpty => data.IsEmpty;

    /// <summary>Creates a <see cref="string"/> representation of the column.</summary>
    public override string ToString()
    {
        if (typeof(T) == typeof(char))
        {
            return new string(GetCharSpan());
        }
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).Decode();
        }
        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }

    /// <summary>Compares the column with a string using ordinal semantics.</summary>
    public bool Equals(string? other)
    {
        if (other is null) return false;

        if (typeof(T) == typeof(char))
        {
            return other.AsSpan().SequenceEqual(GetCharSpan());
        }
        if (typeof(T) == typeof(byte))
        {
            return new Utf8SpanParser(GetByteSpan()).EqualsString(other, StringComparison.Ordinal);
        }
        return false;
    }

    /// <summary>Returns the underlying span with surrounding quotes removed, if present.</summary>
    /// <param name="quote">Quote character (defaults to double quote).</param>
    public ReadOnlySpan<T> Unquote(T quote)
    {
        var span = data;
        if (span.Length >= 2 && span[0].Equals(quote) && span[^1].Equals(quote))
        {
            return span[1..^1];
        }
        return span;
    }

    /// <summary>Returns the underlying span with surrounding quotes removed, if present.</summary>
    public ReadOnlySpan<T> Unquote()
    {
        if (typeof(T) == typeof(char))
        {
            var quote = (T)(object)'"';
            return Unquote(quote);
        }
        if (typeof(T) == typeof(byte))
        {
            var quote = (T)(object)(byte)'"';
            return Unquote(quote);
        }
        return data;
    }

    /// <summary>Unquotes the column (if needed) and returns it as a <see cref="string"/>, collapsing doubled quotes.</summary>
    /// <param name="quote">Quote character (defaults to double quote).</param>
    public string UnquoteToString(T quote)
    {
        if (typeof(T) == typeof(char))
        {
            return UnquoteToStringChar((char)(object)quote);
        }
        if (typeof(T) == typeof(byte))
        {
            return UnquoteToStringByte((byte)(object)quote);
        }
        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }

    /// <summary>Unquotes the column (if needed) and returns it as a <see cref="string"/>, collapsing doubled quotes.</summary>
    public string UnquoteToString()
    {
        if (typeof(T) == typeof(char))
        {
            return UnquoteToStringChar('"');
        }
        if (typeof(T) == typeof(byte))
        {
            return UnquoteToStringByte((byte)'"');
        }
        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }

    /// <summary>
    /// Unquotes and unescapes the column, handling both doubled quotes (RFC 4180) and escape sequences.
    /// </summary>
    /// <param name="quote">Quote character (defaults to double quote).</param>
    /// <param name="escape">Optional escape character (e.g., backslash). When specified, escape sequences like \" are processed.</param>
    public string UnquoteToString(T quote, T? escape)
    {
        if (typeof(T) == typeof(char))
        {
            return UnquoteToStringCharWithEscape((char)(object)quote, escape is null ? null : (char)(object)escape);
        }
        if (typeof(T) == typeof(byte))
        {
            var byteQuote = (byte)(object)quote;
            var byteEscape = escape is null ? (byte?)null : (byte)(object)escape;
            return UnquoteToStringByteWithEscape(byteQuote, byteEscape);
        }
        throw new NotSupportedException($"Element type {typeof(T)} is not supported.");
    }

    // ========== Private helper methods ==========

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<char> GetCharSpan() =>
        MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T, char>(ref MemoryMarshal.GetReference(data)), data.Length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<byte> GetByteSpan() =>
        MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(data)), data.Length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string Decode() => new Utf8SpanParser(GetByteSpan()).Decode();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string UnquoteToStringChar(char quote)
        => new CsvPipeColumnText(quote, escape: null, enableQuotedFields: true).Decode(GetCharSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string UnquoteToStringByte(byte quote)
        => new CsvPipeColumnText(quote, escape: null, enableQuotedFields: true).Decode(GetByteSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string UnquoteToStringByteWithEscape(byte quote, byte? escape)
        => new CsvPipeColumnText(quote, escape, enableQuotedFields: true).Decode(GetByteSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string UnquoteToStringCharWithEscape(char quote, char? escape)
        => new CsvPipeColumnText(quote, escape, enableQuotedFields: true).Decode(GetCharSpan());
}
