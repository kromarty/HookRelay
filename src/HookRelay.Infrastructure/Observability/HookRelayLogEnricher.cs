using System.Diagnostics;
using HookRelay.Core.Observability;
using Serilog.Core;
using Serilog.Events;

namespace HookRelay.Infrastructure.Observability;

public sealed class HookRelayLogEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(propertyFactory);

        if (Activity.Current is { } activity)
        {
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("TraceId", activity.TraceId.ToString()));
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("SpanId", activity.SpanId.ToString()));
        }

        var updates = SanitizeProperties(logEvent.Properties);
        if (updates is not null)
        {
            foreach (var updated in updates)
            {
                logEvent.AddOrUpdateProperty(updated);
            }
        }
    }

    internal static List<LogEventProperty>? SanitizeProperties(IReadOnlyDictionary<string, LogEventPropertyValue> properties)
    {
        List<LogEventProperty>? updates = null;
        foreach (var (name, value) in properties)
        {
            if (SensitiveDataRedactor.IsSensitivePropertyName(name))
            {
                updates ??= [];
                updates.Add(new LogEventProperty(name, new ScalarValue(SensitiveDataRedactor.RedactedValue)));
                continue;
            }

            if (TryRedactValue(value, out var redactedValue))
            {
                updates ??= [];
                updates.Add(new LogEventProperty(name, redactedValue));
            }
        }

        return updates;
    }

    internal static IReadOnlyList<LogEventProperty> BuildSanitizedPropertyList(
        IReadOnlyDictionary<string, LogEventPropertyValue> properties)
    {
        var result = new List<LogEventProperty>(properties.Count);
        foreach (var (name, value) in properties)
        {
            if (SensitiveDataRedactor.IsSensitivePropertyName(name))
            {
                result.Add(new LogEventProperty(name, new ScalarValue(SensitiveDataRedactor.RedactedValue)));
            }
            else if (TryRedactValue(value, out var redactedValue))
            {
                result.Add(new LogEventProperty(name, redactedValue));
            }
            else
            {
                result.Add(new LogEventProperty(name, value));
            }
        }

        return result;
    }

    private static bool TryRedactValue(LogEventPropertyValue value, out LogEventPropertyValue redactedValue)
    {
        switch (value)
        {
            case ScalarValue { Value: string text }:
                var scrubbed = SensitiveDataRedactor.Redact(text);
                if (!ReferenceEquals(scrubbed, text) && !string.Equals(scrubbed, text, StringComparison.Ordinal))
                {
                    redactedValue = new ScalarValue(scrubbed);
                    return true;
                }

                break;

            case SequenceValue sequence:
                var sequenceChanged = false;
                var elements = new List<LogEventPropertyValue>(sequence.Elements.Count);
                foreach (var element in sequence.Elements)
                {
                    if (TryRedactValue(element, out var updatedElement))
                    {
                        sequenceChanged = true;
                        elements.Add(updatedElement);
                    }
                    else
                    {
                        elements.Add(element);
                    }
                }

                if (sequenceChanged)
                {
                    redactedValue = new SequenceValue(elements);
                    return true;
                }

                break;

            case StructureValue structure:
                var structureChanged = false;
                var properties = new List<LogEventProperty>(structure.Properties.Count);
                foreach (var prop in structure.Properties)
                {
                    if (SensitiveDataRedactor.IsSensitivePropertyName(prop.Name))
                    {
                        structureChanged = true;
                        properties.Add(new LogEventProperty(prop.Name, new ScalarValue(SensitiveDataRedactor.RedactedValue)));
                    }
                    else if (TryRedactValue(prop.Value, out var updatedProp))
                    {
                        structureChanged = true;
                        properties.Add(new LogEventProperty(prop.Name, updatedProp));
                    }
                    else
                    {
                        properties.Add(prop);
                    }
                }

                if (structureChanged)
                {
                    redactedValue = new StructureValue(properties, structure.TypeTag);
                    return true;
                }

                break;

            case DictionaryValue dictionary:
                var dictionaryChanged = false;
                var pairs = new List<KeyValuePair<ScalarValue, LogEventPropertyValue>>(dictionary.Elements.Count);
                foreach (var pair in dictionary.Elements)
                {
                    if (pair.Key.Value is string keyName && SensitiveDataRedactor.IsSensitivePropertyName(keyName))
                    {
                        dictionaryChanged = true;
                        pairs.Add(new KeyValuePair<ScalarValue, LogEventPropertyValue>(
                            pair.Key,
                            new ScalarValue(SensitiveDataRedactor.RedactedValue)));
                    }
                    else if (TryRedactValue(pair.Value, out var updatedVal))
                    {
                        dictionaryChanged = true;
                        pairs.Add(new KeyValuePair<ScalarValue, LogEventPropertyValue>(pair.Key, updatedVal));
                    }
                    else
                    {
                        pairs.Add(pair);
                    }
                }

                if (dictionaryChanged)
                {
                    redactedValue = new DictionaryValue(pairs);
                    return true;
                }

                break;
        }

        redactedValue = value;
        return false;
    }
}

