using System.Diagnostics;
using HookRelay.Core.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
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

    [Fact]
    public void CreateClient_EmptyServiceName_FailsHostStartup()
    {
        using var factory = _factory.WithWebHostBuilder(
            builder => builder.UseSetting("OpenTelemetry:ServiceName", string.Empty));

        Should.Throw<OptionsValidationException>(() => factory.CreateClient());
    }

    [Fact]
    public void CreateClient_DefaultTestHost_KeepsOpenTelemetryActiveWithoutOtlpExport()
    {
        using var client = _factory.CreateClient();
        using var source = new ActivitySource("HookRelay");

        using var activity = source.StartActivity("probe");

        client.ShouldNotBeNull();
        activity.ShouldNotBeNull();
    }

    [Fact]
    public void CreateClient_WithOtlpExporterEnabled_BuildsOpenTelemetryProviders()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OpenTelemetry:EnableOtlpExporter", "true");
            builder.UseSetting("OpenTelemetry:ServiceName", "HookRelay.Api.IntegrationTest");
            builder.UseSetting("OpenTelemetry:OtlpEndpoint", "http://localhost:4319");
        });

        using var client = factory.CreateClient();
        var otelOptions = factory.Services.GetRequiredService<IOptions<OpenTelemetryOptions>>().Value;
        var tracerProvider = factory.Services.GetRequiredService<TracerProvider>();
        var meterProvider = factory.Services.GetRequiredService<MeterProvider>();

        client.ShouldNotBeNull();
        otelOptions.ServiceName.ShouldBe("HookRelay.Api.IntegrationTest");
        otelOptions.OtlpEndpoint.ShouldBe("http://localhost:4319");
        otelOptions.EnableOtlpExporter.ShouldBeTrue();
        tracerProvider.ShouldNotBeNull();
        meterProvider.ShouldNotBeNull();
    }

    [Fact]
    public void CreateClient_EmptyAdminApiKey_FailsHostStartup()
    {
        using var factory = _factory.WithWebHostBuilder(
            builder => builder.UseSetting("Admin:ApiKey", string.Empty));

        Should.Throw<OptionsValidationException>(() => factory.CreateClient());
    }

    [Fact]
    public void CreateClient_EmptyDatabaseConnectionString_FailsHostStartup()
    {
        using var factory = _factory.WithWebHostBuilder(
            builder => builder.UseSetting("Database:ConnectionString", string.Empty));

        Should.Throw<OptionsValidationException>(() => factory.CreateClient());
    }

    [Fact]
    public void CreateClient_LeaseSecondsNotGreaterThanTimeout_FailsHostStartup()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Delivery:RequestTimeoutSeconds", "30");
            builder.UseSetting("Delivery:LeaseSeconds", "30");
        });

        Should.Throw<OptionsValidationException>(() => factory.CreateClient());
    }

    [Theory]
    [InlineData("Circuit:FailureThreshold", "0")]
    [InlineData("Circuit:CooldownSeconds", "10")]
    [InlineData("Circuit:MaxCooldownSeconds", "60")]
    [InlineData("Circuit:MaxTripsBeforeDisable", "0")]
    public void CreateClient_InvalidCircuitOptions_FailsHostStartup(string key, string value)
    {
        using var factory = _factory.WithWebHostBuilder(
            builder => builder.UseSetting(key, value));

        Should.Throw<OptionsValidationException>(() => factory.CreateClient());
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("bad\0path")]
    public void CreateClient_InvalidDataProtectionKeysPath_FailsHostStartup(string keysPath)
    {
        using var factory = _factory.WithWebHostBuilder(
            builder => builder.UseSetting("DataProtection:KeysPath", keysPath));

        Should.Throw<OptionsValidationException>(() => factory.CreateClient());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("31")]
    public void CreateClient_InvalidHealthCheckTimeout_FailsHostStartup(string timeoutSeconds)
    {
        using var factory = _factory.WithWebHostBuilder(
            builder => builder.UseSetting("Database:HealthCheckTimeoutSeconds", timeoutSeconds));

        Should.Throw<OptionsValidationException>(() => factory.CreateClient());
    }

    [Fact]
    public void CreateClient_RequireKeysPathWithoutKeysPath_FailsHostStartup()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("DataProtection:RequireKeysPath", "true");
            builder.UseSetting("DataProtection:KeysPath", string.Empty);
        });

        Should.Throw<OptionsValidationException>(() => factory.CreateClient());
    }
}
