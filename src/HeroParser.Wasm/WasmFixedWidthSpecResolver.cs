using System;
using System.Collections.Generic;
using System.Text;
using HeroParser.FixedWidths;

namespace HeroParser.Wasm;

/// <summary>Normalized fixed-width column metadata derived from JSON <see cref="WasmColumnSpec"/> entries.</summary>
internal readonly record struct ResolvedFixedWidthSpec(
    string Name,
    int Start,
    int Length,
    FieldAlignment WriteAlignment,
    FieldAlignment ReadAlignment,
    char PadChar,
    bool HasExplicitReadTrim);

/// <summary>Validates, resolves, reads, and formats fixed-width column layouts for WASM bindings.</summary>
internal sealed class WasmFixedWidthSpecResolver
{
    public static ResolvedFixedWidthSpec[] Resolve(
        List<WasmColumnSpec> specs,
        bool rejectOverlaps,
        out ResolvedFixedWidthSpec[] sortedSpecs,
        out int rowWidth)
    {
        var resolved = new ResolvedFixedWidthSpec[specs.Count];
        int cursor = 0;

        for (int i = 0; i < specs.Count; i++)
        {
            WasmColumnSpec spec = specs[i];
            if (spec.Length <= 0)
                throw new ArgumentOutOfRangeException(nameof(specs), spec.Length, "Column length must be positive.");
            if (spec.Start is < 0)
                throw new ArgumentOutOfRangeException(nameof(specs), spec.Start, "Column start offset cannot be negative.");

            int start = spec.Start ?? cursor;
            if ((long)start + spec.Length > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(specs), start, "Column end offset exceeds maximum row length.");

            cursor = start + spec.Length;
            bool hasExplicitReadTrim = !string.IsNullOrWhiteSpace(spec.Alignment) || !string.IsNullOrEmpty(spec.PadChar);
            FieldAlignment alignment = ParseAlignment(spec.Alignment);
            resolved[i] = new ResolvedFixedWidthSpec(
                spec.Name ?? string.Empty,
                start,
                spec.Length,
                alignment,
                alignment,
                ParsePadChar(spec.PadChar),
                hasExplicitReadTrim);
        }

        sortedSpecs = [.. resolved];
        Array.Sort(sortedSpecs, static (a, b) => a.Start.CompareTo(b.Start));

        if (rejectOverlaps)
        {
            for (int i = 1; i < sortedSpecs.Length; i++)
            {
                ResolvedFixedWidthSpec prev = sortedSpecs[i - 1];
                ResolvedFixedWidthSpec curr = sortedSpecs[i];
                if (curr.Start < prev.Start + prev.Length)
                {
                    throw new ArgumentException(
                        $"Column '{curr.Name}' (start {curr.Start}, length {curr.Length}) overlaps with column '{prev.Name}' (start {prev.Start}, length {prev.Length}).",
                        nameof(specs));
                }
            }
        }

        rowWidth = 0;
        foreach (var col in sortedSpecs)
        {
            int end = col.Start + col.Length;
            if (end > rowWidth)
                rowWidth = end;
        }

        return resolved;
    }

    public static bool HasAnyExplicitReadTrim(ResolvedFixedWidthSpec[] specs)
    {
        for (int i = 0; i < specs.Length; i++)
        {
            if (specs[i].HasExplicitReadTrim)
                return true;
        }
        return false;
    }

    public static string ReadField(FixedWidthCharSpanRow row, ResolvedFixedWidthSpec spec)
    {
        if (!spec.HasExplicitReadTrim)
            return row.GetRawField(spec.Start, spec.Length).CharSpan.Trim().ToString();

        return row.GetField(spec.Start, spec.Length, spec.PadChar, spec.ReadAlignment).ToString();
    }

    public static void WritePositionedRow(
        StringBuilder sb,
        ResolvedFixedWidthSpec[] sortedSpecs,
        ReadOnlySpan<string> values,
        char[] rowBuffer)
    {
        Array.Fill(rowBuffer, ' ');
        for (int i = 0; i < sortedSpecs.Length; i++)
        {
            ResolvedFixedWidthSpec col = sortedSpecs[i];
            string value = values[i];
            ReadOnlySpan<char> valueSpan = value.Length > col.Length
                ? value.AsSpan(0, col.Length)
                : value.AsSpan();
            Span<char> target = rowBuffer.AsSpan(col.Start, col.Length);
            target.Fill(col.PadChar);

            int offset = col.WriteAlignment switch
            {
                FieldAlignment.Right => col.Length - valueSpan.Length,
                FieldAlignment.Center => (col.Length - valueSpan.Length) / 2,
                _ => 0
            };
            valueSpan.CopyTo(target[offset..]);
        }

        sb.Append(rowBuffer);
        sb.Append("\r\n");
    }

    private static FieldAlignment ParseAlignment(string? alignment) => alignment?.Trim().ToLowerInvariant() switch
    {
        "right" => FieldAlignment.Right,
        "center" => FieldAlignment.Center,
        "none" => FieldAlignment.None,
        _ => FieldAlignment.Left,
    };

    private static char ParsePadChar(string? padChar)
    {
        if (string.IsNullOrEmpty(padChar))
            return ' ';

        char ch = padChar[0];
        if (ch is '\r' or '\n')
            throw new ArgumentException("Pad character cannot be a line terminator ('\\r' or '\\n').", nameof(padChar));

        return ch;
    }
}
