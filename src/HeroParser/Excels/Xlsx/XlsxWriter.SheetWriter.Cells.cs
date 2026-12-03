using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using HeroParser.Excels.Core;

namespace HeroParser.Excels.Xlsx;

public sealed partial class XlsxWriter
{
    public sealed partial class SheetWriter
    {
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
            else
            {
                ValidateCellTextLength(value.Length);
                if (sharedStrings.TryGetOrAdd(value, out int ssIndex))
                    WriteSharedStringCell(columnIndex, ssIndex, styleIndex);
                else
                    WriteInlineStringCell(columnIndex, value, styleIndex);
            }
        }

        private void WriteSharedStringCell(int columnIndex, int ssIndex, int? styleIndex)
        {
            ValidateColumnIndex(columnIndex);
            WriteRaw(cellStringOpen);              // <c r="
            WriteCellRef(columnIndex);             // B3
            if (styleIndex is not null)
            {
                WriteRaw("\" s=\""u8);
                WriteInt(styleIndex.Value);
                WriteRaw("\" t=\"s\"><v>"u8);
            }
            else
            {
                WriteRaw(cellStringTypeAttr);          // " t="s"><v>
            }
            WriteInt(ssIndex);                     // 42
            WriteRaw(cellValueClose);              // </v></c>
        }

        private void WriteInlineStringCell(int columnIndex, ReadOnlySpan<char> text, int? styleIndex)
        {
            ValidateColumnIndex(columnIndex);
            WriteRaw(cellStringOpen);              // <c r="
            WriteCellRef(columnIndex);             // B3
            if (styleIndex is not null)
            {
                WriteRaw("\" s=\""u8);
                WriteInt(styleIndex.Value);
            }
            WriteRaw(cellInlineStringTypeAttr);    // " t="inlineStr"><is><t
            if (!text.IsEmpty && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])))
            {
                WriteRaw(inlinePreserveAttr);      //  xml:space="preserve">
            }
            else
            {
                EnsureSpace(1);
                buffer[bufferPos++] = (byte)'>';
            }
            WriteXmlEscapedText(text);
            WriteRaw(cellInlineStringClose);       // </t></is></c>
        }

        private void WriteXmlEscapedText(ReadOnlySpan<char> value)
        {
            int chunkStart = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                switch (ch)
                {
                    case '&':
                        if (i > chunkStart)
                            WriteUtf8Chunk(value[chunkStart..i]);
                        WriteRaw(xmlAmp);
                        chunkStart = i + 1;
                        break;
                    case '<':
                        if (i > chunkStart)
                            WriteUtf8Chunk(value[chunkStart..i]);
                        WriteRaw(xmlLt);
                        chunkStart = i + 1;
                        break;
                    case '>':
                        if (i > chunkStart)
                            WriteUtf8Chunk(value[chunkStart..i]);
                        WriteRaw(xmlGt);
                        chunkStart = i + 1;
                        break;
                    case '\r':
                        if (i > chunkStart)
                            WriteUtf8Chunk(value[chunkStart..i]);
                        WriteRaw(xmlCr);
                        chunkStart = i + 1;
                        break;
                    default:
                        if (char.IsSurrogate(ch))
                        {
                            if (!char.IsHighSurrogate(ch) || i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                                throw new ArgumentException("String contains an unpaired Unicode surrogate character which is invalid in XML.", nameof(value));
                            i++; // Keep the validated surrogate pair together in the UTF-8 chunk.
                        }
                        else if ((ch < 0x20 && ch is not ('\t' or '\n' or '\r')) || ch is '\uFFFE' or '\uFFFF')
                        {
                            throw new ArgumentException($"String contains invalid XML character 0x{(int)ch:X4}.", nameof(value));
                        }
                        break;
                }
            }

            if (value.Length > chunkStart)
                WriteUtf8Chunk(value[chunkStart..]);
        }

        private void WriteUtf8Chunk(ReadOnlySpan<char> chunk)
        {
            while (!chunk.IsEmpty)
            {
                int available = buffer.Length - bufferPos;
                if (available < 4)
                {
                    Flush();
                    available = buffer.Length;
                }

                int maxChars = Math.Min(chunk.Length, available / 3);
                if (maxChars == 0)
                    maxChars = char.IsHighSurrogate(chunk[0]) && chunk.Length > 1 ? 2 : 1;
                else if (maxChars < chunk.Length && char.IsHighSurrogate(chunk[maxChars - 1]))
                    maxChars = maxChars > 1 ? maxChars - 1 : 2;

                int bytesWritten = Encoding.UTF8.GetBytes(chunk[..maxChars], buffer.AsSpan(bufferPos));
                bufferPos += bytesWritten;
                chunk = chunk[maxChars..];
            }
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
            WriteRaw(cellStringOpen);              // <c r="
            WriteCellRef(columnIndex);             // B3
            if (styleIndex is not null)
            {
                WriteRaw("\" s=\""u8);
                WriteInt(styleIndex.Value);
                WriteRaw("\"><v>"u8);
            }
            else
            {
                WriteRaw(cellNumOpen);                 // " ><v>
            }
            WriteDouble(value);                    // 3.14159
            WriteRaw(cellValueClose);              // </v></c>
        }

        /// <summary>Writes a boolean cell (1 for true, 0 for false).</summary>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="value">The boolean value.</param>
        /// <param name="styleIndex">The optional style index.</param>
        public void WriteCellBoolean(int columnIndex, bool value, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            WriteRaw(cellStringOpen);              // <c r="
            WriteCellRef(columnIndex);             // B3
            if (styleIndex is not null)
            {
                WriteRaw("\" s=\""u8);
                WriteInt(styleIndex.Value);
                WriteRaw("\" t=\"b\"><v>"u8);
            }
            else
            {
                WriteRaw(cellBoolOpen);                // " t="b"><v>
            }
            EnsureSpace(1);
            buffer[bufferPos++] = value ? (byte)'1' : (byte)'0';
            WriteRaw(cellValueClose);              // </v></c>
        }

        /// <summary>Writes a date cell as an OA date serial number with a date style.</summary>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="value">The date/time value.</param>
        /// <param name="styleIndex">The optional style index. Defaults to 1 (date style).</param>
        public void WriteCellDate(int columnIndex, DateTime value, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            double oaDate = value.ToOADate();
            WriteRaw(cellStringOpen);              // <c r="
            WriteCellRef(columnIndex);             // B3

            int actualStyleIndex = styleIndex ?? 1;
            WriteRaw("\" s=\""u8);
            WriteInt(actualStyleIndex);
            WriteRaw("\"><v>"u8);

            WriteDouble(oaDate);                   // 45123.5
            WriteRaw(cellValueClose);              // </v></c>
        }

        /// <summary>Writes an empty cell (no value element).</summary>
        /// <param name="columnIndex">The 1-based column index.</param>
        /// <param name="styleIndex">The optional style index.</param>
        public void WriteCellEmpty(int columnIndex, int? styleIndex = null)
        {
            ValidateColumnIndex(columnIndex);
            WriteRaw(cellStringOpen);              // <c r="
            WriteCellRef(columnIndex);             // B3
            if (styleIndex is not null)
            {
                WriteRaw("\" s=\""u8);
                WriteInt(styleIndex.Value);
                WriteRaw("\" />"u8);
            }
            else
            {
                WriteRaw(cellEmptyClose);              // " />
            }
        }
    }
}
