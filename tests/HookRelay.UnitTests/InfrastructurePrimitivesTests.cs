using HookRelay.Infrastructure.Security;
using HookRelay.Infrastructure.Services;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class InfrastructurePrimitivesTests
{
    [Fact]
    public void ApiKeyGenerator_Generate_ProducesExpectedFormatAndValidHash()
    {
        var generated = ApiKeyGenerator.Generate();

        generated.Secret.ShouldStartWith(ApiKeyGenerator.KeyHeaderPrefix);
        generated.Prefix.Length.ShouldBe(ApiKeyGenerator.DisplayPrefixLength);
        generated.Secret.ShouldStartWith(generated.Prefix);
        generated.Hash.Length.ShouldBe(64);
        ApiKeyGenerator.VerifyHashFixedTime(generated.Hash, ApiKeyGenerator.ComputeSha256Hex(generated.Secret)).ShouldBeTrue();
        ApiKeyGenerator.VerifyHashFixedTime(generated.Hash, ApiKeyGenerator.ComputeSha256Hex("hr_live_wrong")).ShouldBeFalse();
    }

    [Fact]
    public void EndpointSecretProtector_GeneratePlaintextSecret_ProducesBase64WhsecSecret()
    {
        var secret = EndpointSecretProtector.GeneratePlaintextSecret();

        secret.ShouldStartWith(EndpointSecretProtector.SecretPrefix);
        var decoded = Convert.FromBase64String(secret[EndpointSecretProtector.SecretPrefix.Length..]);
        decoded.Length.ShouldBe(32);
    }

    [Fact]
    public void CursorPagination_EncodeAndDecode_RoundTripsUuidV7()
    {
        var original = Guid.CreateVersion7();

        var encoded = CursorPagination.EncodeCursor(original);
        var decodedOk = CursorPagination.TryDecodeCursor(encoded, out var decoded);

        decodedOk.ShouldBeTrue();
        decoded.ShouldBe(original);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-valid-base64!")]
    [InlineData("AAAA")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA")]
    public void CursorPagination_TryDecodeInvalidCursor_ReturnsFalse(string? cursor)
    {
        CursorPagination.TryDecodeCursor(cursor, out _).ShouldBeFalse();
    }
}

