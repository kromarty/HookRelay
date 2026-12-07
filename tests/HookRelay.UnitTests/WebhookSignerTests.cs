using System.Text;
using HookRelay.Verification;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class WebhookSignerTests
{
    private const string PrimarySecret = "whsec_c3VwZXItc2VjcmV0LWtleS0zMi1ieXRlcy0xMjM0NTY=";
    private const string SecondarySecret = "whsec_YW5vdGhlci1zZWNyZXQta2V5LTMyLWJ5dGVzLTY1NA==";

    [Fact]
    public void Sign_FixedAsciiTestVector_ProducesExpectedLowercaseHexSignature()
    {
        var signature = WebhookSigner.Sign(
            PrimarySecret,
            "0194f2c8-7a31-7c10-9b5e-2d3f4a5b6c7d",
            1700000000,
            """{"id":1}""");

        signature.ShouldBe("v1=4ab4e3bfcc675f49068257ca85a9638662dcdca52b99c51c3f9a20a192332edd");
    }

    [Fact]
    public void Sign_FixedUtf8TestVector_MatchesRawBytesOverload()
    {
        const string deliveryId = "deliv-utf8";
        const long timestamp = 1700000123;
        const string body = """{"msg":"Привет"}""";

        var stringSignature = WebhookSigner.Sign(PrimarySecret, deliveryId, timestamp, body);
        var bytesSignature = WebhookSigner.Sign(PrimarySecret, deliveryId, timestamp, Encoding.UTF8.GetBytes(body));

        stringSignature.ShouldBe("v1=3d3d4e35e48988aba7757791a22edffb33e0ad74719b30f800e3c37ce6f4df0d");
        bytesSignature.ShouldBe(stringSignature);
    }

    [Fact]
    public void Sign_MultipleSecrets_FormatsSpaceSeparatedSignatures()
    {
        const string deliveryId = "0194f2c8-7a31-7c10-9b5e-2d3f4a5b6c7d";
        const long timestamp = 1700000000;
        const string body = """{"id":1}""";

        var combined = WebhookSigner.Sign([PrimarySecret, SecondarySecret], deliveryId, timestamp, body);
        var first = WebhookSigner.Sign(PrimarySecret, deliveryId, timestamp, body);
        var second = WebhookSigner.Sign(SecondarySecret, deliveryId, timestamp, body);

        combined.ShouldBe($"{first} {second}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-prefixed")]
    [InlineData("whsec_")]
    [InlineData("whsec_!!!not-base64!!!")]
    public void Sign_InvalidSecret_ThrowsArgumentException(string invalidSecret)
    {
        Should.Throw<ArgumentException>(() =>
            WebhookSigner.Sign(invalidSecret, "deliv-1", 1700000000, "{}"));
    }

    [Fact]
    public void Sign_EmptySecretList_ThrowsArgumentException()
    {
        Should.Throw<ArgumentException>(() =>
            WebhookSigner.Sign(Array.Empty<string>(), "deliv-1", 1700000000, "{}"));
    }

    [Theory]
    [InlineData(PrimarySecret, true)]
    [InlineData(SecondarySecret, true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("not-prefixed", false)]
    [InlineData("whsec_", false)]
    [InlineData("whsec_!!!invalid!!!", false)]
    public void IsValidSecret_VariousInputs_ReturnsExpected(string? secret, bool expected)
    {
        WebhookSigner.IsValidSecret(secret).ShouldBe(expected);
    }
}

