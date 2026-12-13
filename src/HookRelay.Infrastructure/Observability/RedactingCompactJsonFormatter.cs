using HookRelay.Core.Observability;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Compact;

namespace HookRelay.Infrastructure.Observability;

public sealed class RedactingCompactJsonFormatter : ITextFormatter
{
    private readonly CompactJsonFormatter _inner = new();

    public void Format(LogEvent logEvent, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(output);

        var sanitizedException = SanitizeException(logEvent.Exception);
        var sanitizedProperties = HookRelayLogEnricher.BuildSanitizedPropertyList(logEvent.Properties);

        var sanitizedEvent = new LogEvent(
            logEvent.Timestamp,
            logEvent.Level,
            sanitizedException,
            logEvent.MessageTemplate,
            sanitizedProperties,
            logEvent.TraceId ?? default,
            logEvent.SpanId ?? default);

        _inner.Format(sanitizedEvent, output);
    }

    private static RedactedException? SanitizeException(Exception? exception)
    {
        if (exception is null)
        {
            return null;
        }

        var redactedText = SensitiveDataRedactor.Redact(exception.ToString());
        return new RedactedException(redactedText);
    }

    private sealed class RedactedException : Exception
    {
        private readonly string _redactedText;

        public RedactedException(string redactedText)
            : base(redactedText)
        {
            _redactedText = redactedText;
        }

        public override string ToString() => _redactedText;
    }
}
