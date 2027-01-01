using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading.Binders;
using HeroParser.JsonLines.Writing.Binders;

namespace HeroParser.JsonLines.Writing;

/// <summary>
/// Writes records with generated code in place of <see cref="System.Text.Json.JsonSerializer"/> where both give the same bytes.
/// </summary>
internal sealed class JsonlGeneratedWriter<T>
{
    private static readonly ConditionalWeakTable<JsonTypeInfo, Resolution> cache = [];

    private readonly IJsonlRecordWriter<T> writer;
    private readonly bool camelCase;
    private readonly int ruleCount;

    private JsonlGeneratedWriter(IJsonlRecordWriter<T> writer, bool camelCase, int ruleCount)
    {
        this.writer = writer;
        this.camelCase = camelCase;
        this.ruleCount = ruleCount;
    }

    /// <summary>Whether a written record still has to go through the full validation.</summary>
    public bool NeedsValidation(T value)
        => ruleCount != 0 && (ruleCount != writer.CheckedRuleCount || !writer.PassesRules(value));

    /// <summary>Creates a writer for a serializer contract, or returns null when only the serializer can write it.</summary>
    public static JsonlGeneratedWriter<T>? Create(JsonTypeInfo typeInfo)
        // Metadata that can still change must be checked again next time.
        => typeInfo.IsReadOnly
            ? cache.GetValue(typeInfo, static ti => new Resolution(Resolve(ti))).Writer
            : Resolve(typeInfo);

    private static JsonlGeneratedWriter<T>? Resolve(JsonTypeInfo typeInfo)
    {
        if (!JsonlRecordBinderFactory.TryGetRecordWriter<T>(out var writer)
            || typeInfo.Type != typeof(T)
            || !new JsonlSerializerContract(typeInfo).AllowsGeneratedWrites(writer.Members, out JsonlNameMatching names)
            || !KeepsNames(typeInfo.Options.Encoder, typeInfo))
        {
            return null;
        }
        return new(writer, names == JsonlNameMatching.CamelCase, JsonlTypeInfoRecordValidator.CountRules(typeInfo));
    }

    /// <summary>Writes a record, or declines and leaves partial output that the caller must drop.</summary>
    public bool TryWrite(T value, JsonlOutputBuffer output, JavaScriptEncoder? encoder)
    {
        var line = new JsonlLineWriter(output, encoder);
        try
        {
            if (!writer.TryWrite(value, camelCase, ref line))
                return false;
        }
        catch (Exception ex) when (ex is NotSupportedException or System.Text.Json.JsonException)
        {
            // From a property of the record. The serializer adds the type and path to the message.
            return false;
        }
        line.Commit();
        return true;
    }

    /// <summary>The generator only accepts names that the default encoder leaves alone. Another encoder may not.</summary>
    private static bool KeepsNames(JavaScriptEncoder? encoder, JsonTypeInfo typeInfo)
    {
        if (encoder is null)
            return true;
        foreach (JsonPropertyInfo property in typeInfo.Properties)
        {
            if (encoder.FindFirstCharacterToEncodeUtf8(Encoding.UTF8.GetBytes(property.Name)) >= 0)
                return false;
        }
        return true;
    }

    private sealed record Resolution(JsonlGeneratedWriter<T>? Writer);
}
