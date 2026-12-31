using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Excels.Core;

namespace HeroParser.Excels.Xlsx;

public sealed partial class XlsxWriter
{
    public sealed partial class SheetWriter
    {
        // Longest reference, attributes, number and closing tags of a cell whose content has a fixed bound.
        private const int MAX_FIXED_CELL_BYTES = 256;
        private const int MAX_NUMBER_TEXT_LENGTH = 40;

        private static ReadOnlySpan<byte> CellStart => "<c r=\""u8;

        /// <summary>Writes a shared-string cell (or inline string when shared-string cache limits are reached).</summary>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="value">The string value.</param>
        /// <param name="styleIndex">The optional style index.</param>
        public void WriteCellString(int columnIndex, string value, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            string sanitised = ApplyInjectionProtection(value);
            ValidateCellTextLength(sanitised?.Length ?? 0);
            if (sharedStrings.TryGetOrAdd(sanitised!, out int ssIndex))
                WriteSharedStringCell(columnIndex, ssIndex, styleIndex);
            else
                WriteInlineStringCell(columnIndex, sanitised.AsSpan(), styleIndex);
        }

        /// <summary>Writes a literal string cell without applying formula injection protection.</summary>
        /// <remarks>Intended for library-generated non-formula encodings such as Base64 binary payloads.</remarks>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="value">The literal string value.</param>
        /// <param name="styleIndex">The optional style index.</param>
        public void WriteCellLiteralString(int columnIndex, string value, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            ValidateCellTextLength(value?.Length ?? 0);
            if (sharedStrings.TryGetOrAdd(value!, out int ssIndex))
                WriteSharedStringCell(columnIndex, ssIndex, styleIndex);
            else
                WriteInlineStringCell(columnIndex, value.AsSpan(), styleIndex);
        }

        /// <summary>Writes a literal character span cell without applying formula injection protection.</summary>
        /// <remarks>Intended for typed scalar values such as <see cref="char"/> and library-generated non-formula encodings.</remarks>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="value">The literal character span.</param>
        /// <param name="styleIndex">The optional style index.</param>
        public void WriteCellLiteralString(int columnIndex, ReadOnlySpan<char> value, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            ValidateCellTextLength(value.Length);
            if (sharedStrings.TryGetOrAdd(value, out int ssIndex))
                WriteSharedStringCell(columnIndex, ssIndex, styleIndex);
            else
                WriteInlineStringCell(columnIndex, value, styleIndex);
        }

        /// <summary>Writes a shared-string cell (or inline string when shared-string cache limits are reached) from a span of characters.</summary>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="value">The character span value.</param>
        /// <param name="styleIndex">The optional style index.</param>
        public void WriteCellString(int columnIndex, ReadOnlySpan<char> value, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            if (injectionProtection != ExcelInjectionProtection.None && IsDangerousLeadingChar(value))
            {
                string sanitised = ApplyInjectionProtectionSpan(value);
                ValidateCellTextLength(sanitised.Length);
                if (sharedStrings.TryGetOrAdd(sanitised, out int ssIndex))
                    WriteSharedStringCell(columnIndex, ssIndex, styleIndex);
                else
                    WriteInlineStringCell(columnIndex, sanitised.AsSpan(), styleIndex);
            }
            else if (!TryWriteNumberText(columnIndex, value, styleIndex))
            {
                ValidateCellTextLength(value.Length);
                if (sharedStrings.TryGetOrAdd(value, out int ssIndex))
                    WriteSharedStringCell(columnIndex, ssIndex, styleIndex);
                else
                    WriteInlineStringCell(columnIndex, value, styleIndex);
            }
        }

        // Opens a cell up to and including its reference: <c r="B3
        // The returned span has room for the longest fixed text and number that can follow.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Span<byte> OpenCell(int columnIndex, out int length)
        {
            var span = output.GetSpan(MAX_FIXED_CELL_BYTES);
            GetCellPrefix(columnIndex).AsSpan(0, PADDED_LENGTH).CopyTo(span);
            // One letter up to column Z, two up to ZZ, then three.
            length = CellStart.Length + (columnIndex <= 26 ? 1 : columnIndex <= 26 + 26 * 26 ? 2 : 3);
            rowNumberText.AsSpan(0, PADDED_LENGTH).CopyTo(span[length..]);
            length += rowNumberLength;
            output.MarkRepeat(columnIndex * 2, length);
            return span;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Append(Span<byte> span, ref int length, ReadOnlySpan<byte> text)
        {
            text.CopyTo(span[length..]);
            length += text.Length;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AppendStyle(Span<byte> span, ref int length, int? styleIndex)
        {
            if (styleIndex is int style)
                AppendStyleIndex(span, ref length, style);
        }

        private static void AppendStyleIndex(Span<byte> span, ref int length, int styleIndex)
        {
            Append(span, ref length, "\" s=\""u8);
            styleIndex.TryFormat(span[length..], out int written, provider: CultureInfo.InvariantCulture);
            length += written;
        }

        private void WriteSharedStringCell(int columnIndex, int ssIndex, int? styleIndex)
        {
            var span = OpenCell(columnIndex, out int length);
            AppendStyle(span, ref length, styleIndex);
            Append(span, ref length, "\" t=\"s\"><v>"u8);
            ssIndex.TryFormat(span[length..], out int written, provider: CultureInfo.InvariantCulture);
            length += written;
            output.MarkRepeat(columnIndex * 2 + 1, length);
            Append(span, ref length, "</v></c>"u8);
            output.Advance(length);
        }

        private void WriteInlineStringCell(int columnIndex, ReadOnlySpan<char> text, int? styleIndex)
        {
            var span = OpenCell(columnIndex, out int length);
            AppendStyle(span, ref length, styleIndex);
            Append(span, ref length, "\" t=\"inlineStr\"><is><t"u8);
            output.Advance(length);
            output.WriteTextTagEnd(text);
            output.WriteEscaped(text);
            output.MarkRepeat(columnIndex * 2 + 1);
            output.Write("</t></is></c>"u8);
        }

        // Number text such as a formatted decimal is mostly distinct per row, so a shared string would cost a
        // lookup, a string and a table entry per cell and save nothing. It stays a text cell.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryWriteNumberText(int columnIndex, ReadOnlySpan<char> text, int? styleIndex)
        {
            if (text.Length is 0 or > MAX_NUMBER_TEXT_LENGTH)
                return false;

            // Only the first character is looked at before the cell is started; nothing is kept if a later one fails.
            int sign = text[0] == '-' ? 1 : 0;
            if (text.Length == sign || !char.IsAsciiDigit(text[sign]))
                return false;

            var span = OpenCell(columnIndex, out int length);
            AppendStyle(span, ref length, styleIndex);
            Append(span, ref length, "\" t=\"inlineStr\"><is><t>"u8);
            var target = span.Slice(length, text.Length);
            target[0] = (byte)text[0];
            for (int i = 1; i < target.Length; i++)
            {
                char c = text[i];
                if (!char.IsAsciiDigit(c) && c != '.')
                    return false;
                target[i] = (byte)c;
            }

            length += text.Length;
            output.MarkRepeat(columnIndex * 2 + 1, length);
            Append(span, ref length, "</t></is></c>"u8);
            output.Advance(length);
            return true;
        }

        private static void ValidateCellTextLength(int length)
        {
            if (length > MAX_CELL_TEXT_LENGTH)
            {
                throw new ExcelException(
                    string.Create(CultureInfo.InvariantCulture, $"Cell text length {length:N0} exceeds Excel's maximum limit of {MAX_CELL_TEXT_LENGTH:N0} characters."));
            }
        }

        internal string PrepareStringCell(string value, bool applyInjectionProtection)
        {
            string result = (applyInjectionProtection ? ApplyInjectionProtection(value) : value) ?? string.Empty;
            ValidateCellTextLength(result.Length);
            ValidateXmlCharacters(result.AsSpan());
            return result;
        }

        private static void ValidateXmlCharacters(ReadOnlySpan<char> value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (char.IsSurrogate(ch))
                {
                    if (!char.IsHighSurrogate(ch) || i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                        throw new ArgumentException("String contains an unpaired Unicode surrogate character which is invalid in XML.", nameof(value));
                    i++;
                }
                else if ((ch < 0x20 && ch is not ('\t' or '\n' or '\r')) || ch is '\uFFFE' or '\uFFFF')
                {
                    throw new ArgumentException($"String contains invalid XML character 0x{(int)ch:X4}.", nameof(value));
                }
            }
        }

        private string ApplyInjectionProtectionSpan(ReadOnlySpan<char> value)
        {
            if (injectionProtection == ExcelInjectionProtection.None || value.IsEmpty)
                return value.ToString();

            if (!IsDangerousLeadingChar(value))
                return value.ToString();

            return injectionProtection switch
            {
                ExcelInjectionProtection.EscapeWithApostrophe => "'" + value.ToString(),
                ExcelInjectionProtection.Sanitize => StripDangerousPrefix(value.ToString()),
                ExcelInjectionProtection.Reject => throw new ExcelException(
                    $"Excel injection detected: cell value starts with dangerous character '{value[0]}'."),
                _ => value.ToString(),
            };
        }

        // Applies the configured injection protection. The check is a single character comparison
        // for non-dangerous values, so the cost on the common path is negligible.
        private string ApplyInjectionProtection(string value)
        {
            if (injectionProtection == ExcelInjectionProtection.None || string.IsNullOrEmpty(value))
                return value;

            if (!IsDangerousLeadingChar(value))
                return value;

            return injectionProtection switch
            {
                ExcelInjectionProtection.EscapeWithApostrophe => "'" + value,
                ExcelInjectionProtection.Sanitize => StripDangerousPrefix(value),
                ExcelInjectionProtection.Reject => throw new ExcelException(
                    $"Excel injection detected: cell value starts with dangerous character '{value[0]}'."),
                _ => value,
            };
        }

        private static bool IsDangerousLeadingChar(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty) return false;
            char first = value[0];
            switch (first)
            {
                case '=':
                case '@':
                case '\t':
                case '\r':
                    return true;
                case '-':
                case '+':
                    if (value.Length == 1) return false;
                    char second = value[1];
                    return !((uint)(second - '0') <= 9 || second == '.');
                default:
                    return false;
            }
        }

        private static string StripDangerousPrefix(string value)
        {
            int start = 0;
            ReadOnlySpan<char> span = value.AsSpan();
            while (start < span.Length && IsDangerousLeadingChar(span[start..]))
            {
                start++;
            }
            return start == 0 ? value : value[start..];
        }

        /// <summary>Writes a numeric cell.</summary>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="value">The numeric value.</param>
        /// <param name="styleIndex">The optional style index.</param>
        public void WriteCellNumber(int columnIndex, double value, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            var span = OpenCell(columnIndex, out int length);
            AppendStyle(span, ref length, styleIndex);
            Append(span, ref length, "\"><v>"u8);
            AppendDouble(span, ref length, value);
            output.MarkRepeat(columnIndex * 2 + 1, length);
            Append(span, ref length, "</v></c>"u8);
            output.Advance(length);
        }

        /// <summary>Writes a boolean cell (1 for true, 0 for false).</summary>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="value">The boolean value.</param>
        /// <param name="styleIndex">The optional style index.</param>
        public void WriteCellBoolean(int columnIndex, bool value, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            var span = OpenCell(columnIndex, out int length);
            AppendStyle(span, ref length, styleIndex);
            Append(span, ref length, value ? "\" t=\"b\"><v>1"u8 : "\" t=\"b\"><v>0"u8);
            output.MarkRepeat(columnIndex * 2 + 1, length);
            Append(span, ref length, "</v></c>"u8);
            output.Advance(length);
        }

        /// <summary>Writes a date cell as an OA date serial number with a date style.</summary>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="value">The date/time value.</param>
        /// <param name="styleIndex">The optional style index. Defaults to 1 (date style).</param>
        public void WriteCellDate(int columnIndex, DateTime value, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            double oaDate = value.ToOADate();
            var span = OpenCell(columnIndex, out int length);
            AppendStyleIndex(span, ref length, styleIndex ?? DATE_STYLE_INDEX);
            Append(span, ref length, "\"><v>"u8);
            AppendDouble(span, ref length, oaDate);
            output.MarkRepeat(columnIndex * 2 + 1, length);
            Append(span, ref length, "</v></c>"u8);
            output.Advance(length);
        }

        /// <summary>Writes an empty cell (no value element).</summary>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="styleIndex">The optional style index.</param>
        public void WriteCellEmpty(int columnIndex, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            var span = OpenCell(columnIndex, out int length);
            AppendStyle(span, ref length, styleIndex);
            Append(span, ref length, "\" />"u8);
            output.Advance(length);
        }

        private static void AppendDouble(Span<byte> span, ref int length, double value)
        {
            int written;
            // Whole numbers below 10^15 print the same digits as an integer, which formats much faster.
            // Negative zero prints as "-0", so it takes the general path.
            long whole = (long)value;
            if (whole == value && whole is > -1_000_000_000_000_000 and < 1_000_000_000_000_000 && (whole != 0 || !double.IsNegative(value)))
                whole.TryFormat(span[length..], out written, provider: CultureInfo.InvariantCulture);
            else
                value.TryFormat(span[length..], out written, provider: CultureInfo.InvariantCulture);
            length += written;
        }
    }
}
