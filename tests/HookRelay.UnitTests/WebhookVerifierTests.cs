using System.Globalization;
using System.Text;
using HookRelay.Verification;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class WebhookVerifierTests
{
    private const string PrimarySecret = "whsec_c3VwZXItc2VjcmV0LWtleS0zMi1ieXRlcy0xMjM0NTY=";
    private const string SecondarySecret = "whsec_YW5vdGhlci1zZWNyZXQta2V5LTMyLWJ5dGVzLTY1NA==";

    [Fact]
    public void Verify_ValidSignatureAndTimestampWithinTolerance_ReturnsTrue()
    {
        const long timestamp = 1700000000;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(timestamp + 60));
        const string deliveryId = "0194f2c8-7a31-7c10-9b5e-2d3f4a5b6c7d";
        const string body = """{"id":1}""";
        var signature = WebhookSigner.Sign(PrimarySecret, deliveryId, timestamp, body);

        var result = WebhookVerifier.Verify(
            PrimarySecret,
            deliveryId,
            timestamp.ToString(CultureInfo.InvariantCulture),
            body,
            signature,
            timeProvider: timeProvider);

        result.ShouldBeTrue();
    }

    [Theory]
    [InlineData(300, true)]
    [InlineData(-300, true)]
    [InlineData(301, false)]
    [InlineData(-301, false)]
    public void Verify_TimestampAtToleranceBoundary_EnforcesDefaultFiveMinuteWindow(long offsetSeconds, bool expected)
    {
        const long timestamp = 1700000000;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(timestamp + offsetSeconds));
        const string deliveryId = "deliv-boundary";
        const string body = """{"ok":true}""";
        var signature = WebhookSigner.Sign(PrimarySecret, deliveryId, timestamp, body);

        var result = WebhookVerifier.Verify(
            PrimarySecret,
            deliveryId,
            timestamp.ToString(CultureInfo.InvariantCulture),
            body,
            signature,
            timeProvider: timeProvider);

        result.ShouldBe(expected);
    }

    [Fact]
    public void Verify_MultipleSignaturesWithUnknownVersionAndGarbage_ReturnsTrueWhenOneValidMatches()
    {
        const long timestamp = 1700000000;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(timestamp));
        const string deliveryId = "deliv-multi";
        const string body = """{"orderId":42}""";
        var validSecondary = WebhookSigner.Sign(SecondarySecret, deliveryId, timestamp, body);
        var header = $"v2=deadbeef v1=not-hex v1=0000 {validSecondary}";

        var result = WebhookVerifier.Verify(
            SecondarySecret,
            deliveryId,
            timestamp.ToString(CultureInfo.InvariantCulture),
            body,
            header,
            timeProvider: timeProvider);

        result.ShouldBeTrue();
    }

    [Fact]
    public void Verify_MultipleAcceptedSecrets_VerifiesAgainstMatchingSecret()
    {
        const long timestamp = 1700000000;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(timestamp));
        const string deliveryId = "deliv-rotation";
        const string body = """{"rotated":true}""";
        var signature = WebhookSigner.Sign(SecondarySecret, deliveryId, timestamp, body);

        var result = WebhookVerifier.Verify(
            [PrimarySecret, SecondarySecret],
            deliveryId,
            timestamp.ToString(CultureInfo.InvariantCulture),
            body,
            signature,
            timeProvider: timeProvider);

        result.ShouldBeTrue();
    }

    [Fact]
    public void Verify_TamperedBody_ReturnsFalse()
    {
        const long timestamp = 1700000000;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(timestamp));
        const string deliveryId = "deliv-tampered";
        var signature = WebhookSigner.Sign(PrimarySecret, deliveryId, timestamp, """{"amount":100}""");

        var result = WebhookVerifier.Verify(
            PrimarySecret,
            deliveryId,
            timestamp.ToString(CultureInfo.InvariantCulture),
            """{"amount":999}""",
            signature,
            timeProvider: timeProvider);

        result.ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, "deliv-1", "1700000000", "{}", "v1=00")]
    [InlineData("bad-secret", "deliv-1", "1700000000", "{}", "v1=00")]
    [InlineData("whsec_!!!", "deliv-1", "1700000000", "{}", "v1=00")]
    [InlineData(PrimarySecret, null, "1700000000", "{}", "v1=00")]
    [InlineData(PrimarySecret, "deliv-1", null, "{}", "v1=00")]
    [InlineData(PrimarySecret, "deliv-1", "not-a-number", "{}", "v1=00")]
    [InlineData(PrimarySecret, "deliv-1", "9223372036854775807", "{}", "v1=00")]
    [InlineData(PrimarySecret, "deliv-1", "-9223372036854775808", "{}", "v1=00")]
    [InlineData(PrimarySecret, "deliv-1", "1700000000", null, "v1=00")]
    [InlineData(PrimarySecret, "deliv-1", "1700000000", "{}", null)]
    [InlineData(PrimarySecret, "deliv-1", "1700000000", "{}", "")]
    [InlineData(PrimarySecret, "deliv-1", "1700000000", "{}", "garbage v1=zzzz v2=abcd")]
    public void Verify_GarbageOrMissingInputs_ReturnsFalseWithoutThrowing(
        string? secret,
        string? deliveryId,
        string? timestamp,
        string? body,
        string? signatureHeader)
    {
        var timeProvider = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1700000000));

        var result = WebhookVerifier.Verify(
            secret,
            deliveryId,
            timestamp,
            body,
            signatureHeader,
            timeProvider: timeProvider);

        result.ShouldBeFalse();
    }

    [Fact]
    public void Verify_RawBytesOverload_VerifiesExactBytes()
    {
        const long timestamp = 1700000000;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(timestamp));
        const string deliveryId = "deliv-bytes";
        var rawBody = Encoding.UTF8.GetBytes("""{"msg":"Привет"}""");
        var signature = WebhookSigner.Sign(PrimarySecret, deliveryId, timestamp, rawBody);

        var result = WebhookVerifier.Verify(
            PrimarySecret,
            deliveryId,
            timestamp.ToString(CultureInfo.InvariantCulture),
            rawBody,
            signature,
            timeProvider: timeProvider);

        result.ShouldBeTrue();
    }
}

