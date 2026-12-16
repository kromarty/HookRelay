using System.Diagnostics;
using HookRelay.Api;
using HookRelay.Core.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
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

    private static WebApplication BuildConfiguredApiApp(IDictionary<string, string?> overrides)
    {
        var builder = ApiHost.CreateBuilder();
        builder.WebHost.UseTestServer();

        var config = new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = "Host=127.0.0.1;Port=5432;Database=hookrelay_stub;Username=hookrelay;Password=hookrelay;Timeout=1;Command Timeout=1",
            ["Database:AutoMigrate"] = "false",
            ["Admin:ApiKey"] = ApiFactory.DefaultAdminKey
        };

        foreach (var kvp in overrides)
        {
            config[kvp.Key] = kvp.Value;
        }

        builder.Configuration.AddInMemoryCollection(config);
        return ApiHost.Build(builder);
    }

    [Theory]
    [InlineData("not-a-valid-url")]
    [InlineData("ftp://localhost:4317")]
    public async Task CreateClient_InvalidOtlpEndpoint_FailsHostStartup(string endpoint)
    {
        await using var app = BuildConfiguredApiApp(new Dictionary<string, string?>
        {
            ["OpenTelemetry:OtlpEndpoint"] = endpoint
        });

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
    }

    [Fact]
    public async Task CreateClient_EmptyServiceName_FailsHostStartup()
    {
        await using var app = BuildConfiguredApiApp(new Dictionary<string, string?>
        {
            ["OpenTelemetry:ServiceName"] = string.Empty
        });

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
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
    public async Task CreateClient_EmptyAdminApiKey_FailsHostStartup()
    {
        await using var app = BuildConfiguredApiApp(new Dictionary<string, string?>
        {
            ["Admin:ApiKey"] = string.Empty
        });

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
    }

    [Fact]
    public async Task CreateClient_EmptyDatabaseConnectionString_FailsHostStartup()
    {
        await using var app = BuildConfiguredApiApp(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = string.Empty
        });

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
    }

    [Fact]
    public async Task CreateClient_LeaseSecondsNotGreaterThanTimeout_FailsHostStartup()
    {
        await using var app = BuildConfiguredApiApp(new Dictionary<string, string?>
        {
            ["Delivery:RequestTimeoutSeconds"] = "30",
            ["Delivery:LeaseSeconds"] = "30"
        });

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
    }

    [Theory]
    [InlineData("Circuit:FailureThreshold", "0")]
    [InlineData("Circuit:CooldownSeconds", "10")]
    [InlineData("Circuit:MaxCooldownSeconds", "60")]
    [InlineData("Circuit:MaxTripsBeforeDisable", "0")]
    public async Task CreateClient_InvalidCircuitOptions_FailsHostStartup(string key, string value)
    {
        await using var app = BuildConfiguredApiApp(new Dictionary<string, string?>
        {
            [key] = value
        });

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("bad\0path")]
    public async Task CreateClient_InvalidDataProtectionKeysPath_FailsHostStartup(string keysPath)
    {
        await using var app = BuildConfiguredApiApp(new Dictionary<string, string?>
        {
            ["DataProtection:KeysPath"] = keysPath
        });

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("31")]
    public async Task CreateClient_InvalidHealthCheckTimeout_FailsHostStartup(string timeoutSeconds)
    {
        await using var app = BuildConfiguredApiApp(new Dictionary<string, string?>
        {
            ["Database:HealthCheckTimeoutSeconds"] = timeoutSeconds
        });

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
    }

    [Fact]
    public async Task CreateClient_RequireKeysPathWithoutKeysPath_FailsHostStartup()
    {
        await using var app = BuildConfiguredApiApp(new Dictionary<string, string?>
        {
            ["DataProtection:RequireKeysPath"] = "true",
            ["DataProtection:KeysPath"] = string.Empty
        });

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
    }
}
