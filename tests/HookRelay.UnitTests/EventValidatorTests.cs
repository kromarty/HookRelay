using System.Text.Json;
using HookRelay.Core.Events;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class EventValidatorTests
{
    private const int DefaultMaxPayloadBytes = 262_144;

    [Fact]
    public void Validate_ValidObjectPayloadAndOptionalKey_ReturnsSuccess()
    {
        using var doc = JsonDocument.Parse("""{"orderId":1234,"total":99.9}""");

        var result = EventValidator.Validate("order.created", doc.RootElement, null, DefaultMaxPayloadBytes);

        result.IsValid.ShouldBeTrue();
        result.FailureKind.ShouldBe(EventValidationFailureKind.None);
        result.NormalizedPayloadJson.ShouldBe("""{"orderId":1234,"total":99.9}""");
        result.NormalizedIdempotencyKey.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Order.Created")]
    [InlineData("order created")]
    [InlineData("order/*")]
    public void Validate_InvalidEventType_ReturnsValidationError(string? eventType)
    {
        using var doc = JsonDocument.Parse("""{"ok":true}""");

        var result = EventValidator.Validate(eventType, doc.RootElement, "key-1", DefaultMaxPayloadBytes);

        result.IsValid.ShouldBeFalse();
        result.FailureKind.ShouldBe(EventValidationFailureKind.ValidationError);
        result.Errors.ShouldContainKey("eventType");
    }

    [Fact]
    public void Validate_EventTypeExceeds100Chars_ReturnsValidationError()
    {
        using var doc = JsonDocument.Parse("""{"ok":true}""");
        var longType = new string('a', 101);

        var result = EventValidator.Validate(longType, doc.RootElement, null, DefaultMaxPayloadBytes);

        result.IsValid.ShouldBeFalse();
        result.FailureKind.ShouldBe(EventValidationFailureKind.ValidationError);
        result.Errors.ShouldContainKey("eventType");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[1,2,3]")]
    [InlineData("\"hello\"")]
    [InlineData("42")]
    [InlineData("true")]
    public void Validate_NonObjectPayload_ReturnsValidationError(string json)
    {
        using var doc = JsonDocument.Parse(json);

        var result = EventValidator.Validate("order.created", doc.RootElement, null, DefaultMaxPayloadBytes);

        result.IsValid.ShouldBeFalse();
        result.FailureKind.ShouldBe(EventValidationFailureKind.ValidationError);
        result.Errors.ShouldContainKey("payload");
    }

    [Fact]
    public void Validate_MissingPayload_ReturnsValidationError()
    {
        var result = EventValidator.Validate("order.created", null, null, DefaultMaxPayloadBytes);

        result.IsValid.ShouldBeFalse();
        result.FailureKind.ShouldBe(EventValidationFailureKind.ValidationError);
        result.Errors.ShouldContainKey("payload");
    }

    [Fact]
    public void Validate_PayloadExceedsMaxBytes_ReturnsPayloadTooLarge()
    {
        var largeValue = new string('x', 200);
        using var doc = JsonDocument.Parse($$"""{"data":"{{largeValue}}"}""");

        var result = EventValidator.Validate("order.created", doc.RootElement, null, maxPayloadBytes: 128);

        result.IsValid.ShouldBeFalse();
        result.FailureKind.ShouldBe(EventValidationFailureKind.PayloadTooLarge);
        result.Errors.ShouldContainKey("payload");
    }

    [Fact]
    public void Validate_PayloadExactlyAtLimit_ReturnsSuccess()
    {
        const string json = """{"a":"1234"}""";
        using var doc = JsonDocument.Parse(json);

        var result = EventValidator.Validate("order.created", doc.RootElement, null, maxPayloadBytes: json.Length);

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_EmptyIdempotencyKey_ReturnsValidationError(string key)
    {
        using var doc = JsonDocument.Parse("""{"ok":true}""");

        var result = EventValidator.Validate("order.created", doc.RootElement, key, DefaultMaxPayloadBytes);

        result.IsValid.ShouldBeFalse();
        result.FailureKind.ShouldBe(EventValidationFailureKind.ValidationError);
        result.Errors.ShouldContainKey("idempotencyKey");
    }

    [Fact]
    public void Validate_IdempotencyKeyExceeds255Chars_ReturnsValidationError()
    {
        using var doc = JsonDocument.Parse("""{"ok":true}""");
        var longKey = new string('k', EventValidator.MaxIdempotencyKeyLength + 1);

        var result = EventValidator.Validate("order.created", doc.RootElement, longKey, DefaultMaxPayloadBytes);

        result.IsValid.ShouldBeFalse();
        result.FailureKind.ShouldBe(EventValidationFailureKind.ValidationError);
        result.Errors.ShouldContainKey("idempotencyKey");
    }

    [Fact]
    public void Validate_IdempotencyKeyAt255Chars_ReturnsSuccess()
    {
        using var doc = JsonDocument.Parse("""{"ok":true}""");
        var key = new string('k', EventValidator.MaxIdempotencyKeyLength);

        var result = EventValidator.Validate("order.created", doc.RootElement, key, DefaultMaxPayloadBytes);

        result.IsValid.ShouldBeTrue();
        result.NormalizedIdempotencyKey.ShouldBe(key);
    }

    [Theory]
    [InlineData("""{"text":"a\u0000b"}""")]
    [InlineData("""{"a\u0000key":"value"}""")]
    [InlineData("""{"nested":[{"text":"\u0000"}]}""")]
    [InlineData("""{"bad":"\uD800"}""")]
    [InlineData("""{"bad":"\uDC00"}""")]
    [InlineData("""{"\uD800":"value"}""")]
    public void Validate_PayloadWithNullCharOrUnpairedSurrogate_ReturnsValidationError(string json)
    {
        using var doc = JsonDocument.Parse(json);

        var result = EventValidator.Validate("order.created", doc.RootElement, null, DefaultMaxPayloadBytes);

        result.IsValid.ShouldBeFalse();
        result.FailureKind.ShouldBe(EventValidationFailureKind.ValidationError);
        result.Errors.ShouldContainKey("payload");
    }

    [Fact]
    public void Validate_PayloadWithValidSurrogatePair_ReturnsSuccess()
    {
        using var doc = JsonDocument.Parse("""{"emoji":"\uD83D\uDE00"}""");

        var result = EventValidator.Validate("order.created", doc.RootElement, null, DefaultMaxPayloadBytes);

        result.IsValid.ShouldBeTrue();
    }
}

