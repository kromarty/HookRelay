using System.Net;
using System.Net.Sockets;
using HookRelay.Core.Options;
using HookRelay.Core.Security;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class EndpointUrlValidatorTests
{
    [Fact]
    public async Task ValidateAsync_PublicHttpsUrl_ReturnsSuccess()
    {
        var resolver = new FakeHostResolver(IPAddress.Parse("93.184.216.34"));
        var validator = new EndpointUrlValidator(resolver);

        var result = await validator.ValidateAsync("https://hooks.example.com/v1/orders", new DeliveryOptions());

        result.IsValid.ShouldBeTrue();
        result.ParsedUri.ShouldNotBeNull();
        result.ErrorMessage.ShouldBeNull();
    }

    [Fact]
    public async Task ValidateAsync_HttpUrlWhenAllowHttpFalse_ReturnsFailure()
    {
        var resolver = new FakeHostResolver(IPAddress.Parse("93.184.216.34"));
        var validator = new EndpointUrlValidator(resolver);

        var result = await validator.ValidateAsync("http://hooks.example.com/orders", new DeliveryOptions());

        result.IsValid.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("URL scheme must be https.");
    }

    [Fact]
    public async Task ValidateAsync_HttpUrlWhenAllowHttpTrue_ReturnsSuccess()
    {
        var resolver = new FakeHostResolver(IPAddress.Parse("93.184.216.34"));
        var validator = new EndpointUrlValidator(resolver);
        var options = new DeliveryOptions { AllowHttp = true };

        var result = await validator.ValidateAsync("http://hooks.example.com/orders", options);

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/relative/path")]
    [InlineData("ftp://hooks.example.com/orders")]
    [InlineData("https://user:pass@hooks.example.com/orders")]
    [InlineData("https://user@hooks.example.com/orders")]
    public async Task ValidateAsync_MalformedOrDisallowedSyntax_ReturnsFailure(string url)
    {
        var resolver = new FakeHostResolver(IPAddress.Parse("93.184.216.34"));
        var validator = new EndpointUrlValidator(resolver);

        var result = await validator.ValidateAsync(url, new DeliveryOptions());

        result.IsValid.ShouldBeFalse();
    }

    [Fact]
    public async Task ValidateAsync_UrlExceedingMaxLength_ReturnsFailure()
    {
        var resolver = new FakeHostResolver(IPAddress.Parse("93.184.216.34"));
        var validator = new EndpointUrlValidator(resolver);
        var longUrl = "https://hooks.example.com/" + new string('a', EndpointUrlValidator.MaxUrlLength);

        var result = await validator.ValidateAsync(longUrl, new DeliveryOptions());

        result.IsValid.ShouldBeFalse();
    }

    [Theory]
    [InlineData("https://127.0.0.1/hook")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://[::1]/hook")]
    [InlineData("https://[::ffff:10.0.0.1]/hook")]
    public async Task ValidateAsync_LiteralPrivateIp_ReturnsFailure(string url)
    {
        var resolver = new FakeHostResolver(IPAddress.Parse("93.184.216.34"));
        var validator = new EndpointUrlValidator(resolver);

        var result = await validator.ValidateAsync(url, new DeliveryOptions());

        result.IsValid.ShouldBeFalse();
    }

    [Fact]
    public async Task ValidateAsync_HostResolvesToMixedPublicAndPrivateIps_ReturnsFailure()
    {
        var resolver = new FakeHostResolver(
            IPAddress.Parse("93.184.216.34"),
            IPAddress.Parse("10.0.0.5"));
        var validator = new EndpointUrlValidator(resolver);

        var result = await validator.ValidateAsync("https://dual.example.com/hook", new DeliveryOptions());

        result.IsValid.ShouldBeFalse();
    }

    [Fact]
    public async Task ValidateAsync_PrivateIpWhenAllowPrivateNetworksTrue_ReturnsSuccess()
    {
        var resolver = new FakeHostResolver(IPAddress.Loopback);
        var validator = new EndpointUrlValidator(resolver);
        var options = new DeliveryOptions { AllowHttp = true, AllowPrivateNetworks = true };

        var result = await validator.ValidateAsync("http://localhost:5100/webhook", options);

        result.IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task ValidateAsync_DnsThrowsSocketException_ReturnsFailure()
    {
        var resolver = new ThrowingHostResolver(SocketError.HostNotFound);
        var validator = new EndpointUrlValidator(resolver);

        var result = await validator.ValidateAsync("https://nonexistent.invalid/hook", new DeliveryOptions());

        result.IsValid.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("URL host could not be resolved.");
    }

    private sealed class FakeHostResolver : IHostResolver
    {
        private readonly IPAddress[] _addresses;

        public FakeHostResolver(params IPAddress[] addresses)
        {
            _addresses = addresses;
        }

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<IPAddress>>(_addresses);
        }
    }

    private sealed class ThrowingHostResolver : IHostResolver
    {
        private readonly SocketError _error;

        public ThrowingHostResolver(SocketError error)
        {
            _error = error;
        }

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken = default)
        {
            throw new SocketException((int)_error);
        }
    }
}

