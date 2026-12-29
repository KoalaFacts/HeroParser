using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading.Binders;
using HeroParser.Validation;

namespace HeroParser.JsonLines.Reading;

/// <summary>
/// Validates deserialized JSONL records against both post-deserialization <see cref="IJsonlRecordValidator{T}"/> rules
/// and <see cref="JsonTypeInfo"/> contract rules (required value-type key presence and fallback property validation).
/// </summary>
internal sealed class JsonlReadContractValidator
{
    private static readonly ConditionalWeakTable<JsonTypeInfo, JsonlReadValidationContract> contractCache = [];

    public static JsonlReadContractValidator Instance { get; } = new();

    public static JsonTypeInfo? TryGetTypeInfo<T>(JsonSerializerOptions options)
        => options.TryGetTypeInfo(typeof(T), out JsonTypeInfo? typeInfo) ? typeInfo : null;

    /// <summary>
    /// Whether <see cref="ValidateDeserialized"/> has nothing left to check for records of exactly this type, once generated
    /// code has checked the rules of <paramref name="checkedRuleCount"/> members.
    /// </summary>
    public static bool HasNoRulesBeyond(int checkedRuleCount, JsonTypeInfo typeInfo)
    {
        JsonlReadValidationContract contract = contractCache.GetValue(typeInfo, static ti => default(JsonlReadValidationContractBuilder).Resolve(ti));
        return typeInfo.Properties.Count > 0
            && !contract.HasTrimmedMetadata
            && contract.UnenforceableRuleError is null
            && contract.PayloadValueRules.Length == 0
            && (contract.ValueRules.Length == checkedRuleCount
                || (contract.ValueRules.Length == 0 && contract.RequiredFields.Length == 0));
    }

    public void ValidateDeserialized<T>(
        T value,
        ReadOnlySpan<byte> utf8,
        JsonTypeInfo? typeInfo,
        IJsonlRecordValidator<T>? validator,
        int rowNumber,
        ValidationMode validationMode = ValidationMode.Strict)
    {
        JsonTypeInfo? effectiveTypeInfo = typeInfo;
        if (effectiveTypeInfo is not null && value is not null)
        {
            Type runtimeType = value.GetType();
            if (runtimeType != effectiveTypeInfo.Type
                && effectiveTypeInfo.Options.TryGetTypeInfo(runtimeType, out JsonTypeInfo? derivedTypeInfo)
                && derivedTypeInfo is not null)
            {
                effectiveTypeInfo = derivedTypeInfo;
            }
        }

        JsonlReadValidationContract contract = effectiveTypeInfo is not null
            ? contractCache.GetValue(effectiveTypeInfo, static ti => default(JsonlReadValidationContractBuilder).Resolve(ti))
            : JsonlReadValidationContract.Empty;

        if (validationMode == ValidationMode.Strict && contract.UnenforceableRuleError is not null)
            throw new JsonlException(JsonlErrorCode.InvalidOptions, contract.UnenforceableRuleError);

        List<ValidationError>? errors = null;
        object?[]? payloadValues = null;
        bool[]? hasPayloadValues = null;
        bool validatePayloadValues = value is not null && contract.PayloadValueRules.Length > 0;
        if (contract.RequiredFields.Length > 0 || validatePayloadValues)
        {
            errors = ValidateUtf8Payload(
                utf8,
                contract,
                validatePayloadValues,
                rowNumber,
                out payloadValues,
                out hasPayloadValues);
        }

        if (effectiveTypeInfo is not null && effectiveTypeInfo.Properties.Count > 0)
        {
            if (contract.ValueRules.Length > 0 && value is not null)
            {
                object record = value;
                for (int i = 0; i < contract.ValueRules.Length; i++)
                {
                    JsonlValidatedProperty entry = contract.ValueRules[i];
                    if (HasPresenceError(errors, entry.PropertyName))
                        continue;

                    object? propValue = entry.Getter(record);
                    errors ??= [];
                    entry.Validation.Validate(propValue, entry.PropertyName, rowNumber, i, errors, CultureInfo.InvariantCulture);
                }
            }

            if (validatePayloadValues)
            {
                int columnOffset = contract.ValueRules.Length;
                for (int i = 0; i < contract.PayloadValueRules.Length; i++)
                {
                    JsonlPayloadValidatedProperty entry = contract.PayloadValueRules[i];
                    if (HasPresenceError(errors, entry.PropertyName))
                        continue;

                    object? propValue = hasPayloadValues is not null && hasPayloadValues[i]
                        ? payloadValues![i]
                        : entry.DefaultValue;
                    errors ??= [];
                    entry.Validation.Validate(propValue, entry.PropertyName, rowNumber, columnOffset + i, errors, CultureInfo.InvariantCulture);
                }
            }
        }

        if (validator is not null
            && (effectiveTypeInfo is null || effectiveTypeInfo.Properties.Count == 0 || contract.HasTrimmedMetadata))
        {
            try
            {
                validator.Validate(value, rowNumber);
            }
            catch (ValidationException vex) when (errors is { Count: > 0 })
            {
                errors.AddRange(vex.Errors);
                throw new ValidationException(errors);
            }
        }

        if (errors is { Count: > 0 })
            throw new ValidationException(errors);
    }

    private static bool HasPresenceError(List<ValidationError>? errors, string propertyName)
    {
        if (errors is null)
            return false;

        for (int i = 0; i < errors.Count; i++)
        {
            if (string.Equals(errors[i].PropertyName, propertyName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static List<ValidationError>? ValidateUtf8Payload(
        ReadOnlySpan<byte> utf8,
        JsonlReadValidationContract contract,
        bool validatePayloadValues,
        int rowNumber,
        out object?[]? payloadValues,
        out bool[]? hasPayloadValues)
    {
        payloadValues = null;
        hasPayloadValues = null;

        var reader = new Utf8JsonReader(utf8, contract.ReaderOptions);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return null;

        int requiredCount = contract.RequiredFields.Length;
        bool[]? rentedSeen = requiredCount <= 64 ? null : new bool[requiredCount];
        Span<bool> seen = requiredCount <= 64 ? stackalloc bool[requiredCount] : rentedSeen;

        int payloadRuleCount = validatePayloadValues ? contract.PayloadValueRules.Length : 0;
        if (payloadRuleCount > 0)
        {
            payloadValues = new object?[payloadRuleCount];
            hasPayloadValues = new bool[payloadRuleCount];
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                continue;

            int matchedPayloadIndex = -1;
            if (contract.CaseInsensitive)
            {
                string? propName = reader.GetString();
                if (propName is not null)
                {
                    for (int i = 0; i < requiredCount; i++)
                    {
                        if (!seen[i] && string.Equals(propName, contract.RequiredFields[i].JsonName, StringComparison.OrdinalIgnoreCase))
                            seen[i] = true;
                    }

                    for (int i = 0; i < payloadRuleCount; i++)
                    {
                        if (string.Equals(propName, contract.PayloadValueRules[i].JsonName, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedPayloadIndex = i;
                            break;
                        }
                    }
                }
            }
            else
            {
                for (int i = 0; i < requiredCount; i++)
                {
                    if (!seen[i] && reader.ValueTextEquals(contract.RequiredFields[i].JsonNameUtf8))
                        seen[i] = true;
                }

                for (int i = 0; i < payloadRuleCount; i++)
                {
                    if (reader.ValueTextEquals(contract.PayloadValueRules[i].JsonNameUtf8))
                    {
                        matchedPayloadIndex = i;
                        break;
                    }
                }
            }

            if (!reader.Read())
                break;

            if (matchedPayloadIndex >= 0)
            {
                JsonlPayloadValidatedProperty payloadRule = contract.PayloadValueRules[matchedPayloadIndex];
                Utf8JsonReader valueReader = reader;
                payloadValues![matchedPayloadIndex] = payloadRule.PropertyTypeInfo is not null
                    ? JsonSerializer.Deserialize(ref valueReader, payloadRule.PropertyTypeInfo)
                    : default(JsonlReadValidationContractBuilder).ReadNumericWithHandling(ref valueReader, payloadRule.PropertyType, payloadRule.EffectiveNumberHandling);
                hasPayloadValues![matchedPayloadIndex] = true;
            }

            reader.Skip();
        }

        List<ValidationError>? errors = null;
        for (int i = 0; i < requiredCount; i++)
        {
            if (seen[i])
                continue;

            JsonlRequiredValueField req = contract.RequiredFields[i];
            errors ??= [];
            errors.Add(new ValidationError
            {
                RowNumber = rowNumber,
                ColumnIndex = 0,
                ColumnName = req.JsonName,
                PropertyName = req.ClrName,
                Rule = "NotNull",
                Message = "Value is required",
                RawValue = "null"
            });
        }

        return errors;
    }
}
