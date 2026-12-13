using System.Diagnostics;
using System.Text.Json;
using HookRelay.Core.Observability;
using HookRelay.Infrastructure.Observability;
using Microsoft.Extensions.Time.Testing;
using Serilog;
using Serilog.Events;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class SensitiveDataRedactionTests
{
    [Fact]
    public void Redact_FullApiKey_MasksKeyWhilePreservingSixteenCharPrefix()
    {
        const string prefix = "hr_live_AbCdEfGh";
        const string fullKey = "hr_live_AbCdEfGhIjKlMnOpQrStUvWxYz123456";
        var input = $"prefix={prefix}, auth={fullKey}";

        var result = SensitiveDataRedactor.Redact(input);

        result.ShouldContain(prefix);
        result.ShouldNotContain(fullKey);
        result.ShouldContain("auth=[REDACTED]");
    }

    [Fact]
    public void Redact_WebhookSecretSignatureBearerAndPassword_MasksAllSecrets()
    {
        const string secret = "whsec_dGVzdC1zZWNyZXQtdmFsdWU=";
        const string sig = "v1=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string input = $"Authorization: Bearer super-secret-token; secret={secret}; sig={sig}; Host=db;Password=my_pass;";

        var result = SensitiveDataRedactor.Redact(input);

        result.ShouldNotContain(secret);
        result.ShouldNotContain("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef");
        result.ShouldNotContain("super-secret-token");
        result.ShouldNotContain("my_pass");
        result.ShouldContain("Bearer [REDACTED]");
        result.ShouldContain("v1=[REDACTED]");
        result.ShouldContain("Password=[REDACTED]");
    }

    [Theory]
    [InlineData("Secret", true)]
    [InlineData("AdminApiKey", true)]
    [InlineData("DatabasePassword", true)]
    [InlineData("AuthorizationHeader", true)]
    [InlineData("ConnectionString", true)]
    [InlineData("KeyPrefix", false)]
    [InlineData("ApiKeyId", false)]
    [InlineData("SignatureVerified", false)]
    [InlineData("PreviousSecretExpiresAt", false)]
    [InlineData("DeliveryId", false)]
    public void IsSensitivePropertyName_ClassifiesPropertiesCorrectly(string propertyName, bool expected)
    {
        SensitiveDataRedactor.IsSensitivePropertyName(propertyName).ShouldBe(expected);
    }

    [Fact]
    public void HookRelayLogEnricher_WithActivityAndSensitiveProperties_OutputsCompactJsonWithTraceIdsAndRedactedSecrets()
    {
        using var writer = new StringWriter();
        using var logger = new LoggerConfiguration()
            .Enrich.With<HookRelayLogEnricher>()
            .WriteTo.Sink(new TextWriterCompactJsonSink(writer))
            .CreateLogger();

        using var activity = new Activity("unit-test-span").Start();
        const string secret = "whsec_c2VjcmV0X2Zvcl90ZXN0";
        const string fullKey = "hr_live_12345678abcdefghijklmnopqrstuvwxyz";
        const string prefix = "hr_live_12345678";

        logger.Information(
            "Processed request for {KeyPrefix} with {Secret} and header {Details}",
            prefix,
            secret,
            $"Bearer {fullKey}");

        var jsonLine = writer.ToString().Trim();
        using var doc = JsonDocument.Parse(jsonLine);
        var root = doc.RootElement;

        root.TryGetProperty("TraceId", out var traceIdProp).ShouldBeTrue();
        traceIdProp.GetString().ShouldBe(activity.TraceId.ToString());
        root.TryGetProperty("SpanId", out var spanIdProp).ShouldBeTrue();
        spanIdProp.GetString().ShouldBe(activity.SpanId.ToString());
        root.GetProperty("KeyPrefix").GetString().ShouldBe(prefix);
        root.GetProperty("Secret").GetString().ShouldBe(SensitiveDataRedactor.RedactedValue);

        jsonLine.ShouldNotContain(secret);
        jsonLine.ShouldNotContain(fullKey);
        jsonLine.ShouldContain(prefix);
    }

    [Fact]
    public void RedactingCompactJsonFormatter_ExceptionContainingSecrets_RedactsExceptionTextAndPreservesTraceIds()
    {
        using var writer = new StringWriter();
        using var logger = new LoggerConfiguration()
            .Enrich.With<HookRelayLogEnricher>()
            .WriteTo.Sink(new TextWriterCompactJsonSink(writer))
            .CreateLogger();

        using var activity = new Activity("exception-redaction-span").Start();
        const string secret = "whsec_ZXhjZXB0aW9uX3NlY3JldA==";
        const string fullKey = "hr_live_abcdefgh1234567890secretkey";
        const string dbPass = "super_db_password";
        var exception = new InvalidOperationException(
            $"Auth failed for Bearer {fullKey} with secret {secret} and Password={dbPass}");

        logger.Error(exception, "Unhandled error for {KeyPrefix}", "hr_live_abcdefgh");

        var jsonLine = writer.ToString().Trim();
        using var doc = JsonDocument.Parse(jsonLine);
        var root = doc.RootElement;

        root.GetProperty("TraceId").GetString().ShouldBe(activity.TraceId.ToString());
        root.GetProperty("SpanId").GetString().ShouldBe(activity.SpanId.ToString());
        root.TryGetProperty("@x", out var exceptionProp).ShouldBeTrue();
        var exceptionText = exceptionProp.GetString()!;

        exceptionText.ShouldContain("Bearer [REDACTED]");
        exceptionText.ShouldContain("Password=[REDACTED]");
        jsonLine.ShouldNotContain(secret);
        jsonLine.ShouldNotContain(fullKey);
        jsonLine.ShouldNotContain(dbPass);
        jsonLine.ShouldContain("hr_live_abcdefgh");
    }

    [Fact]
    public void Redact_WebhookSecretWithBase64Padding_MasksEntireSecretWithoutTrailingEquals()
    {
        const string secret = "whsec_dGVzdA==";
        var input = $"secret={secret} done";

        var result = SensitiveDataRedactor.Redact(input);

        result.ShouldBe("secret=[REDACTED] done");
        result.ShouldNotContain("==");
        result.ShouldNotContain("whsec_");
    }

    [Fact]
    public void RedactingCompactJsonFormatter_BearerAndPasswordBeforeEscapedQuotes_ProducesValidJsonAndRedactsSecrets()
    {
        using var writer = new StringWriter();
        using var logger = new LoggerConfiguration()
            .Enrich.With<HookRelayLogEnricher>()
            .WriteTo.Sink(new TextWriterCompactJsonSink(writer))
            .CreateLogger();

        const string bearerToken = "abc123secretToken";
        const string dbPass = "p@ssw0rd!";
        logger.Information(
            "Header {Payload}",
            $"\"Bearer {bearerToken}\" and \"Password={dbPass}\"");

        var jsonLine = writer.ToString().Trim();
        using var doc = JsonDocument.Parse(jsonLine);
        var payload = doc.RootElement.GetProperty("Payload").GetString()!;

        payload.ShouldContain("Bearer [REDACTED]");
        payload.ShouldContain("Password=[REDACTED]");
        jsonLine.ShouldNotContain(bearerToken);
        jsonLine.ShouldNotContain(dbPass);
    }

    [Fact]
    public void Redact_QuotedAndBackslashPasswords_MasksFullPassword()
    {
        const string input = """Host=pg;Password="s3cr;et";Pwd="s3\"cr;et";Password='single;quote';Password=ab\cd;User=hook""";

        var result = SensitiveDataRedactor.Redact(input);

        result.ShouldNotContain("s3cr");
        result.ShouldNotContain("et");
        result.ShouldNotContain("single");
        result.ShouldNotContain("quote");
        result.ShouldNotContain("ab");
        result.ShouldNotContain("cd");
        result.ShouldBe("Host=pg;Password=[REDACTED];Pwd=[REDACTED];Password=[REDACTED];Password=[REDACTED];User=hook");
    }

    [Fact]
    public void RedactingCompactJsonFormatter_QuotedAndBackslashPasswordsInPropertyAndException_ProducesValidJsonAndMasksSecrets()
    {
        using var writer = new StringWriter();
        using var logger = new LoggerConfiguration()
            .Enrich.With<HookRelayLogEnricher>()
            .WriteTo.Sink(new TextWriterCompactJsonSink(writer))
            .CreateLogger();

        const string quotedPass = "s3cr;et";
        const string escapedQuotePass = """s3\"cr;et""";
        const string backslashPass = @"ab\cd";
        var ex = new InvalidOperationException(
            $"Connection failed for Password=\"{quotedPass}\";Pwd=\"{escapedQuotePass}\";Password={backslashPass};");

        logger.Error(
            ex,
            "Failed with {Details}",
            $"Password=\"{quotedPass}\" Password={backslashPass}; Bearer tok123");

        var jsonLine = writer.ToString().Trim();
        using var doc = JsonDocument.Parse(jsonLine);
        var root = doc.RootElement;

        var details = root.GetProperty("Details").GetString()!;
        details.ShouldContain("Password=[REDACTED]");
        details.ShouldContain("Bearer [REDACTED]");

        var exceptionText = root.GetProperty("@x").GetString()!;
        exceptionText.ShouldContain("Password=[REDACTED]");
        exceptionText.ShouldContain("Pwd=[REDACTED]");

        jsonLine.ShouldNotContain(quotedPass);
        jsonLine.ShouldNotContain("s3");
        jsonLine.ShouldNotContain("cr;et");
        jsonLine.ShouldNotContain(@"ab\cd");
        jsonLine.ShouldNotContain("tok123");
    }

    [Fact]
    public void Redact_TruncatedQuotedPassword_MasksUntilEndOfString()
    {
        var doubleQuoted = SensitiveDataRedactor.Redact("Host=pg;Password=\"s3cr;e");
        var singleQuoted = SensitiveDataRedactor.Redact("Host=pg;Pwd='s3cr;e");

        doubleQuoted.ShouldBe("Host=pg;Password=[REDACTED]");
        singleQuoted.ShouldBe("Host=pg;Pwd=[REDACTED]");
    }

    [Fact]
    public void QueueMetricsSnapshot_StalenessThreshold_ReturnsFreshUntilExpired()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        var snapshot = new QueueMetricsSnapshot(timeProvider);

        snapshot.TryGetFresh(out _).ShouldBeFalse();

        snapshot.Update(5, 2, 1, 0, TimeSpan.FromSeconds(30));
        snapshot.TryGetFresh(out var fresh).ShouldBeTrue();
        fresh.PendingDeliveries.ShouldBe(5);
        fresh.ActiveEndpoints.ShouldBe(2);
        fresh.CircuitOpenEndpoints.ShouldBe(1);
        fresh.DisabledEndpoints.ShouldBe(0);

        timeProvider.Advance(TimeSpan.FromSeconds(30));
        snapshot.TryGetFresh(out _).ShouldBeTrue();

        timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        snapshot.TryGetFresh(out _).ShouldBeFalse();
    }

    private sealed class TextWriterCompactJsonSink : Serilog.Core.ILogEventSink
    {
        private readonly TextWriter _writer;
        private readonly RedactingCompactJsonFormatter _formatter = new();

        public TextWriterCompactJsonSink(TextWriter writer)
        {
            _writer = writer;
        }

        public void Emit(LogEvent logEvent)
        {
            _formatter.Format(logEvent, _writer);
        }
    }
}
