using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using System.Xml;

namespace HeroParser.Excels.Xlsx;

/// <summary>
/// Forward-only XML tokenizer for worksheets and shared strings that works on UTF-8 bytes without creating strings.
/// </summary>
/// <remarks>
/// Malformed markup, invalid characters, undefined entities, document type declarations and oversized documents throw
/// <see cref="XmlException"/>, as <see cref="XmlReader"/> does. Namespaces
/// are not resolved and duplicate attributes are not reported; callers match local names only.
/// White-space-only text is dropped unless <c>xml:space="preserve"</c> applies.
/// </remarks>
internal sealed partial class XlsxXmlReader : IDisposable
{
    private const int BUFFER_SIZE = 65536;

    // What ends a plain run of text: markup, entities, line breaks to normalise and characters XML forbids.
    private static readonly SearchValues<byte> textSpecials = SearchValues.Create(
        [.. "<&"u8, .. Enumerable.Range(0, 32).Where(c => c is not ('\t' or '\n')).Select(c => (byte)c)]);

    private readonly Stream stream;
    private readonly long maxCharacters;
    private byte[] buffer = ArrayPool<byte>.Shared.Rent(BUFFER_SIZE);
    private int position;
    private int length;
    private bool endOfStream;
    private long characters;

    // Qualified names of the open elements, back to back, to check end tags.
    private byte[] openNames = new byte[256];
    private Element[] open = new Element[16];
    private bool rootSeen;

    private Attribute[] attributes = new Attribute[8];
    private int attributeCount;
    private int localNameStart;
    private int nameEnd;

    public XlsxXmlReader(Stream stream, long maxCharacters)
    {
        this.stream = stream;
        this.maxCharacters = maxCharacters;
        Fill();
        this.stream = SkipByteOrderMarkAndTranscode(stream);
    }

    /// <summary>Whether the current tag opens an element; otherwise it closes one.</summary>
    public bool IsStart { get; private set; }

    /// <summary>Whether the current tag is an element without content, such as <c>&lt;row/&gt;</c>. It has no end tag.</summary>
    public bool IsEmptyElement { get; private set; }

    /// <summary>The number of open elements, including the one a start tag just opened.</summary>
    public int Depth { get; private set; }

    /// <summary>The name of the current tag without its prefix. Valid until the next read.</summary>
    public ReadOnlySpan<byte> LocalName => buffer.AsSpan(localNameStart, nameEnd - localNameStart);

    /// <summary>Moves to the next start or end tag, skipping text. Returns false at the end of the document.</summary>
    public bool ReadTag()
    {
        while (true)
        {
            int markup = buffer.AsSpan(position, length - position).IndexOf((byte)'<');
            if (markup < 0)
            {
                CheckTextOutsideRoot(length);
                position = length;
                if (Fill())
                    continue;
                if (Depth > 0 || !rootSeen)
                    ThrowUnexpectedEnd();
                return false;
            }

            CheckTextOutsideRoot(position + markup);
            position += markup;
            if (ReadMarkup(target: null))
                return true;
        }
    }

    /// <summary>Gets a decoded attribute of the current start tag by its qualified name. Valid until the next read.</summary>
    public bool TryGetAttribute(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        foreach (ref readonly var attribute in attributes.AsSpan(0, attributeCount))
        {
            if (buffer.AsSpan(attribute.NameStart, attribute.NameEnd - attribute.NameStart).SequenceEqual(name))
            {
                value = AttributeValue(attribute);
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>Finds the prefix that the current start tag declares for a namespace.</summary>
    public bool TryGetDeclaredPrefix(ReadOnlySpan<byte> namespaceUri, out ReadOnlySpan<byte> prefix)
    {
        foreach (ref readonly var attribute in attributes.AsSpan(0, attributeCount))
        {
            ReadOnlySpan<byte> name = buffer.AsSpan(attribute.NameStart, attribute.NameEnd - attribute.NameStart);
            if (name.StartsWith("xmlns:"u8) && AttributeValue(attribute).SequenceEqual(namespaceUri))
            {
                prefix = name[6..];
                return true;
            }
        }

        prefix = default;
        return false;
    }

    /// <summary>
    /// Appends the text of the element whose start tag was just read, nested elements included, and moves to its end tag.
    /// </summary>
    public void ReadText(XlsxByteBuffer target)
    {
        int depth = Depth;
        while (true)
        {
            int runStart = target.Length;
            ReadTextRun(target);
            if (target.Length > runStart)
                CheckRun(target, runStart);

            // CDATA and comments split text runs, and nested tags are passed over.
            if (ReadMarkup(target) && !IsStart && Depth < depth)
                return;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (buffer.Length == 0)
            return;

        ArrayPool<byte>.Shared.Return(buffer);
        buffer = [];
        position = length = 0;
        stream.Dispose();
    }

    private void CheckRun(XlsxByteBuffer target, int runStart)
    {
        var run = target.Written[runStart..];
        if (run[0] <= ' ' && run.IndexOfAnyExcept(" \t\r\n"u8) < 0)
        {
            if (!open[Depth - 1].PreserveSpace)
                target.Truncate(runStart);
        }
        else if (!Ascii.IsValid(run) && !Utf8.IsValid(run))
        {
            throw Error("Invalid UTF-8 text");
        }
    }

    // Copies text up to the next '<', decoding entities and normalising line breaks.
    private void ReadTextRun(XlsxByteBuffer target)
    {
        while (true)
        {
            var available = buffer.AsSpan(position, length - position);
            int special = available.IndexOfAny(textSpecials);
            if (special < 0)
            {
                target.Append(available);
                position = length;
                if (!Fill())
                    ThrowUnexpectedEnd();
                continue;
            }

            target.Append(available[..special]);
            position += special;
            switch (buffer[position])
            {
                case (byte)'<':
                    return;
                case (byte)'&':
                    ReadEntity(target);
                    break;
                case (byte)'\r':
                    position++;
                    if (position < length || Fill())
                    {
                        // \r\n and a lone \r both read as \n.
                        if (buffer[position] == '\n')
                            position++;
                    }
                    target.Append((byte)'\n');
                    break;
                default:
                    throw Error($"Invalid character 0x{buffer[position]:X2}");
            }
        }
    }

    private void ReadEntity(XlsxByteBuffer target)
    {
        int semicolon;
        while ((semicolon = buffer.AsSpan(position, length - position).IndexOf((byte)';')) < 0)
        {
            // The longest valid reference is far shorter than this.
            if (length - position > 64 || !Fill())
                throw Error("Unterminated entity");
        }

        Span<byte> decoded = stackalloc byte[4];
        int written = DecodeEntity(buffer.AsSpan(position + 1, semicolon - 1), decoded);
        target.Append(decoded[..written]);
        position += semicolon + 1;
    }

    private int DecodeEntity(ReadOnlySpan<byte> name, Span<byte> decoded)
    {
        if (name.Length > 1 && name[0] == '#')
        {
            bool hex = name[1] == 'x';
            var digits = name[(hex ? 2 : 1)..];
            if (!uint.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out uint value)
                || !Rune.IsValid(value) || (value < 0x20 && value is not ('\t' or '\n' or '\r')) || value is 0xFFFE or 0xFFFF)
            {
                throw Error("Invalid character reference");
            }

            return new Rune(value).EncodeToUtf8(decoded);
        }

        decoded[0] = name.SequenceEqual("amp"u8) ? (byte)'&'
            : name.SequenceEqual("lt"u8) ? (byte)'<'
            : name.SequenceEqual("gt"u8) ? (byte)'>'
            : name.SequenceEqual("quot"u8) ? (byte)'"'
            : name.SequenceEqual("apos"u8) ? (byte)'\''
            : throw Error("Reference to an undefined entity");
        return 1;
    }

    private ReadOnlySpan<byte> AttributeValue(in Attribute attribute)
    {
        ReadOnlySpan<byte> raw = buffer.AsSpan(attribute.ValueStart, attribute.ValueEnd - attribute.ValueStart);
        return attribute.HasEntity ? DecodeAttribute(raw) : raw;
    }

    private byte[] DecodeAttribute(ReadOnlySpan<byte> raw)
    {
        // A decoded entity is never longer than its reference.
        var decoded = new byte[raw.Length];
        Span<byte> character = stackalloc byte[4];
        int written = 0;
        while (!raw.IsEmpty)
        {
            if (raw[0] != '&')
            {
                decoded[written++] = raw[0];
                raw = raw[1..];
                continue;
            }

            int semicolon = raw.IndexOf((byte)';');
            if (semicolon < 0)
                throw Error("Unterminated entity");
            int count = DecodeEntity(raw[1..semicolon], character);
            character[..count].CopyTo(decoded.AsSpan(written));
            written += count;
            raw = raw[(semicolon + 1)..];
        }

        return decoded[..written];
    }

    private void CheckTextOutsideRoot(int end)
    {
        if (Depth == 0 && buffer.AsSpan(position, end - position).IndexOfAnyExcept(" \t\r\n"u8) >= 0)
            throw Error("Text is not allowed outside the root element");
    }

    // Keeps the unread bytes and reads more behind them. Returns false at the end of the stream.
    private bool Fill()
    {
        if (endOfStream)
            return false;

        int unread = length - position;
        if (unread == buffer.Length)
        {
            var larger = ArrayPool<byte>.Shared.Rent(checked(buffer.Length * 2));
            buffer.AsSpan(position, unread).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = larger;
        }
        else if (position > 0)
        {
            buffer.AsSpan(position, unread).CopyTo(buffer);
        }

        position = 0;
        length = unread;
        int read = stream.Read(buffer, length, buffer.Length - length);
        if (read == 0)
        {
            endOfStream = true;
            return false;
        }

        characters += Encoding.UTF8.GetCharCount(buffer, length, read);
        length += read;
        if (characters > maxCharacters)
            throw Error($"The document exceeds the limit of {maxCharacters} characters");
        return true;
    }

    [DoesNotReturn]
    private void ThrowUnexpectedEnd() => throw Error("Unexpected end of the document");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private XmlException Error(string message)
        => new(string.Create(CultureInfo.InvariantCulture, $"{message}, near character {Math.Max(0, characters - (length - position))} of the document."));

    private struct Element
    {
        public int NameStart;
        public int NameEnd;
        public bool PreserveSpace;
    }

    private struct Attribute
    {
        public int NameStart;
        public int NameEnd;
        public int ValueStart;
        public int ValueEnd;
        public bool HasEntity;
    }
}
