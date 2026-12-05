using Microsoft.Extensions.Options;
using Shouldly;

namespace HookRelay.IntegrationTests;

public sealed class OptionsStartupTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public OptionsStartupTests(ApiFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("not-a-valid-url")]
    [InlineData("ftp://localhost:4317")]
    public void CreateClient_InvalidOtlpEndpoint_FailsHostStartup(string endpoint)
    {
        using var factory = _factory.WithWebHostBuilder(
            builder => builder.UseSetting("OpenTelemetry:OtlpEndpoint", endpoint));

        Should.Throw<OptionsValidationException>(() => factory.CreateClient());
    }
}

