using System.Runtime.CompilerServices;

namespace HeroParser.Excels.Xlsx;

internal sealed partial class XlsxXmlReader
{
    private const byte SPACE = 1;
    private const byte NAME_START = 2;
    private const byte NAME = 4;
    // Ends an attribute value or needs a closer look inside one.
    private const byte VALUE_SPECIAL = 8;

    private static readonly byte[] byteClasses = CreateByteClasses();

    private static ReadOnlySpan<byte> CommentStart => "<!--"u8;
    private static ReadOnlySpan<byte> CDataStart => "<![CDATA["u8;

    // Reads the markup at the current '<'. Returns true for a start or end tag; comments, processing instructions and
    // CDATA return false after CDATA text was appended to the target.
    private bool ReadMarkup(XlsxByteBuffer? target)
    {
        // The tag is scanned within the buffered bytes. When it runs past them, more are read and it starts over.
        while (true)
        {
            int next = position + 1;
            if (next < length)
            {
                switch (buffer[next])
                {
                    case (byte)'/':
                        if (TryReadEndTag())
                            return true;
                        break;
                    case (byte)'?':
                        SkipPast("?>"u8);
                        return false;
                    case (byte)'!':
                        if (TryReadDeclaration(target))
                            return false;
                        break;
                    default:
                        if (TryReadStartTag())
                            return true;
                        break;
                }
            }

            // At least doubling the unread bytes keeps the repeated scans of a very long tag linear in its length.
            int wanted = (length - position) * 2L > int.MaxValue ? int.MaxValue : (length - position) * 2;
            if (!Fill())
                ThrowUnexpectedEnd();
            while (length - position < wanted && Fill())
            {
            }
        }
    }

    private bool TryReadEndTag()
    {
        if (Depth == 0)
            throw Error("End tag without a start tag");

        ref var element = ref open[Depth - 1];
        var name = openNames.AsSpan(element.NameStart, element.NameEnd - element.NameStart);
        int start = position + 2;
        int end = start + name.Length;
        if (end >= length)
            return false;
        if (!buffer.AsSpan(start, name.Length).SequenceEqual(name))
            throw Error("End tag does not match the start tag");

        int close = end;
        while (close < length && IsSpace(buffer[close]))
            close++;
        if (close == length)
            return false;
        if (buffer[close] != '>')
            throw Error("End tag does not match the start tag");

        localNameStart = LocalStart(start, end);
        nameEnd = end;
        position = close + 1;
        attributeCount = 0;
        IsStart = false;
        IsEmptyElement = false;
        Depth--;
        return true;
    }

    private bool TryReadStartTag()
    {
        var bytes = buffer.AsSpan(0, length);
        int start = position + 1;
        byte[] classes = byteClasses;
        int at = start;
        while (at < bytes.Length && (classes[bytes[at]] & NAME) != 0)
            at++;
        if (at == bytes.Length)
            return false;
        if (at == start || !IsNameStart(bytes[start]))
            throw Error("Invalid element name");

        int end = at;
        attributeCount = 0;
        bool? preserveSpace = null;
        while (true)
        {
            int beforeSpace = at;
            while (at < bytes.Length && IsSpace(bytes[at]))
                at++;
            if (at == bytes.Length)
                return false;

            byte current = bytes[at];
            if (current == '>')
            {
                IsEmptyElement = false;
                break;
            }

            if (current == '/')
            {
                if (at + 1 == bytes.Length)
                    return false;
                if (bytes[++at] != '>')
                    throw Error("Invalid start tag");
                IsEmptyElement = true;
                break;
            }

            if (at == beforeSpace || !IsNameStart(current))
                throw Error("Invalid attribute");
            if (!TryReadAttribute(bytes, ref at))
                return false;

            ref readonly var attribute = ref attributes[attributeCount - 1];
            if (attribute.NameEnd - attribute.NameStart == 9 && bytes[attribute.NameStart..attribute.NameEnd].SequenceEqual("xml:space"u8))
                preserveSpace = AttributeValue(attribute).Trim(" \t\r\n"u8).SequenceEqual("preserve"u8);
        }

        if (Depth == 0 && rootSeen)
            throw Error("The document has more than one root element");

        rootSeen = true;
        IsStart = true;
        localNameStart = LocalStart(start, end);
        nameEnd = end;
        position = at + 1;
        if (!IsEmptyElement)
            Push(bytes[start..end], preserveSpace);
        return true;
    }

    private bool TryReadAttribute(ReadOnlySpan<byte> bytes, ref int at)
    {
        byte[] classes = byteClasses;
        int nameStart = at;
        while (at < bytes.Length && (classes[bytes[at]] & NAME) != 0)
            at++;
        int attributeNameEnd = at;
        while (at < bytes.Length && IsSpace(bytes[at]))
            at++;
        if (at == bytes.Length)
            return false;
        if (bytes[at++] != '=')
            throw Error("Attribute without a value");
        while (at < bytes.Length && IsSpace(bytes[at]))
            at++;
        if (at == bytes.Length)
            return false;

        byte quote = bytes[at++];
        if (quote is not ((byte)'"' or (byte)'\''))
            throw Error("Attribute value without quotes");

        int valueStart = at;
        bool hasEntity = false;
        for (; at < bytes.Length; at++)
        {
            byte value = bytes[at];
            if ((classes[value] & VALUE_SPECIAL) == 0)
                continue;
            if (value == quote)
                break;
            if (value == '&')
                hasEntity = true;
            else if (value is not ((byte)'"' or (byte)'\''))
                throw Error("Invalid character in an attribute value");
        }

        if (at == bytes.Length)
            return false;

        if (attributeCount == attributes.Length)
            Array.Resize(ref attributes, attributes.Length * 2);
        attributes[attributeCount++] = new Attribute
        {
            NameStart = nameStart,
            NameEnd = attributeNameEnd,
            ValueStart = valueStart,
            ValueEnd = at,
            HasEntity = hasEntity
        };
        at++;
        return true;
    }

    // Returns false when the buffer ends before it is clear what the "<!" starts.
    private bool TryReadDeclaration(XlsxByteBuffer? target)
    {
        ReadOnlySpan<byte> rest = buffer.AsSpan(position, length - position);
        if (rest.StartsWith(CommentStart))
        {
            position += CommentStart.Length;
            SkipPast("-->"u8);
            return true;
        }

        if (rest.StartsWith(CDataStart))
        {
            if (Depth == 0)
                throw Error("CDATA is not allowed outside the root element");
            position += CDataStart.Length;
            ReadCData(target);
            return true;
        }

        if (CommentStart.StartsWith(rest) || CDataStart.StartsWith(rest))
            return false;

        throw Error("Document type declarations are prohibited, and other declarations are invalid here");
    }

    private void ReadCData(XlsxByteBuffer? target)
    {
        int start = target?.Length ?? 0;
        while (true)
        {
            int end = buffer.AsSpan(position, length - position).IndexOf("]]>"u8);
            // Without an end, the last two bytes may be the start of one.
            int count = end >= 0 ? end : Math.Max(0, length - position - 2);
            target?.Append(buffer.AsSpan(position, count));
            position += count;
            if (end >= 0)
            {
                position += 3;
                break;
            }

            if (!Fill())
                ThrowUnexpectedEnd();
        }

        if (target is not null)
            NormaliseCData(target, start);
    }

    private void NormaliseCData(XlsxByteBuffer target, int start)
    {
        var text = target.Written[start..];
        if (text.IndexOfAnyInRange((byte)0, (byte)0x1F) >= 0)
        {
            byte[] copy = text.ToArray();
            target.Truncate(start);
            for (int i = 0; i < copy.Length; i++)
            {
                byte value = copy[i];
                if (value < ' ' && !IsSpace(value))
                    throw Error($"Invalid character 0x{value:X2}");
                if (value == '\r' && i + 1 < copy.Length && copy[i + 1] == '\n')
                    continue;
                target.Append(value == '\r' ? (byte)'\n' : value);
            }
        }

        if (!System.Text.Unicode.Utf8.IsValid(target.Written[start..]))
            throw Error("Invalid UTF-8 text");
    }

    private void SkipPast(ReadOnlySpan<byte> terminator)
    {
        while (true)
        {
            int end = buffer.AsSpan(position, length - position).IndexOf(terminator);
            if (end >= 0)
            {
                position += end + terminator.Length;
                return;
            }

            // The last bytes may be the start of the terminator.
            position = Math.Max(position, length - (terminator.Length - 1));
            if (!Fill())
                ThrowUnexpectedEnd();
        }
    }

    private void Push(ReadOnlySpan<byte> name, bool? preserveSpace)
    {
        if (Depth == open.Length)
            Array.Resize(ref open, open.Length * 2);

        int nameStart = Depth == 0 ? 0 : open[Depth - 1].NameEnd;
        if (openNames.Length - nameStart < name.Length)
            Array.Resize(ref openNames, Math.Max(openNames.Length * 2, nameStart + name.Length));
        name.CopyTo(openNames.AsSpan(nameStart));
        open[Depth] = new Element
        {
            NameStart = nameStart,
            NameEnd = nameStart + name.Length,
            PreserveSpace = preserveSpace ?? (Depth > 0 && open[Depth - 1].PreserveSpace)
        };
        Depth++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int LocalStart(int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            if (buffer[i] == ':')
                return i + 1;
        }

        return start;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSpace(byte value) => (byteClasses[value] & SPACE) != 0;

    private static bool IsNameStart(byte value) => (byteClasses[value] & NAME_START) != 0;

    private static byte[] CreateByteClasses()
    {
        var classes = new byte[256];
        for (int i = 0; i < classes.Length; i++)
        {
            char c = (char)i;
            // Bytes from 0x80 belong to characters that are nearly all allowed in names.
            bool nameStart = char.IsAsciiLetter(c) || c is '_' or ':' or >= (char)0x80;
            if (nameStart)
                classes[i] |= NAME_START;
            if (nameStart || char.IsAsciiDigit(c) || c is '-' or '.')
                classes[i] |= NAME;
            if (c is ' ' or '\t' or '\r' or '\n')
                classes[i] |= SPACE;
            else if (c is < ' ' or '"' or '\'' or '<' or '&')
                classes[i] |= VALUE_SPECIAL;
        }

        return classes;
    }
}
