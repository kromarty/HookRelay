using System.Text;
using System.Text.Json;
using HookRelay.Core.Matching;

namespace HookRelay.Core.Events;

public enum EventValidationFailureKind
{
    None = 0,
    ValidationError = 1,
    PayloadTooLarge = 2
}

public readonly record struct EventValidationResult(
    EventValidationFailureKind FailureKind,
    IReadOnlyDictionary<string, string[]> Errors,
    string? NormalizedPayloadJson,
    string? NormalizedIdempotencyKey)
{
    public bool IsValid => FailureKind == EventValidationFailureKind.None;

    public static EventValidationResult Success(string payloadJson, string? idempotencyKey) =>
        new(
            EventValidationFailureKind.None,
            new Dictionary<string, string[]>(StringComparer.Ordinal),
            payloadJson,
            idempotencyKey);

    public static EventValidationResult ValidationFailure(IReadOnlyDictionary<string, string[]> errors) =>
        new(EventValidationFailureKind.ValidationError, errors, null, null);

    public static EventValidationResult TooLarge(string message) =>
        new(
            EventValidationFailureKind.PayloadTooLarge,
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["payload"] = [message]
            },
            null,
            null);
}

public static class EventValidator
{
    public const int MaxIdempotencyKeyLength = 255;
    public const int MaxPayloadDepth = 64;

    public static EventValidationResult Validate(
        string? eventType,
        JsonElement? payload,
        string? idempotencyKey,
        int maxPayloadBytes)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        if (!EventTypeMatcher.IsValidEventType(eventType))
        {
            errors["eventType"] =
                [$"EventType must match ^[a-z0-9_.-]{{1,{EventTypeMatcher.MaxEventTypeLength}}}$."];
        }

        string? normalizedIdempotencyKey = null;
        if (idempotencyKey is not null)
        {
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                errors["idempotencyKey"] = ["Idempotency-Key header must not be empty."];
            }
            else if (idempotencyKey.Length > MaxIdempotencyKeyLength)
            {
                errors["idempotencyKey"] = [$"Idempotency-Key must not exceed {MaxIdempotencyKeyLength} characters."];
            }
            else
            {
                normalizedIdempotencyKey = idempotencyKey;
            }
        }

        string? rawPayload = null;
        if (!payload.HasValue || payload.Value.ValueKind == JsonValueKind.Undefined)
        {
            errors["payload"] = ["Payload is required."];
        }
        else if (payload.Value.ValueKind != JsonValueKind.Object)
        {
            errors["payload"] = ["Payload must be a JSON object."];
        }
        else
        {
            rawPayload = payload.Value.GetRawText();
            if (Encoding.UTF8.GetByteCount(rawPayload) > maxPayloadBytes)
            {
                return EventValidationResult.TooLarge(
                    $"Payload size must not exceed {maxPayloadBytes} bytes.");
            }

            var payloadError = ValidateJsonElementForJsonb(payload.Value, depth: 0);
            if (payloadError is not null)
            {
                errors["payload"] = [payloadError];
            }
        }

        if (errors.Count > 0)
        {
            return EventValidationResult.ValidationFailure(errors);
        }

        return EventValidationResult.Success(rawPayload!, normalizedIdempotencyKey);
    }

    private static string? ValidateJsonElementForJsonb(JsonElement element, int depth)
    {
        if (depth > MaxPayloadDepth)
        {
            return $"Payload nesting depth must not exceed {MaxPayloadDepth}.";
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    string propertyName;
                    try
                    {
                        propertyName = property.Name;
                    }
                    catch (InvalidOperationException)
                    {
                        return "Payload must not contain null characters (\\u0000) or unpaired UTF-16 surrogates.";
                    }

                    if (ContainsNullOrInvalidSurrogate(propertyName))
                    {
                        return "Payload must not contain null characters (\\u0000) or unpaired UTF-16 surrogates.";
                    }

                    var childError = ValidateJsonElementForJsonb(property.Value, depth + 1);
                    if (childError is not null)
                    {
                        return childError;
                    }
                }

                return null;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var itemError = ValidateJsonElementForJsonb(item, depth + 1);
                    if (itemError is not null)
                    {
                        return itemError;
                    }
                }

                return null;

            case JsonValueKind.String:
                string? value;
                try
                {
                    value = element.GetString();
                }
                catch (InvalidOperationException)
                {
                    return "Payload must not contain null characters (\\u0000) or unpaired UTF-16 surrogates.";
                }

                if (value is not null && ContainsNullOrInvalidSurrogate(value))
                {
                    return "Payload must not contain null characters (\\u0000) or unpaired UTF-16 surrogates.";
                }

                return null;

            default:
                return null;
        }
    }

    private static bool ContainsNullOrInvalidSurrogate(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\0')
            {
                return true;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return true;
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }

        return false;
    }
}
