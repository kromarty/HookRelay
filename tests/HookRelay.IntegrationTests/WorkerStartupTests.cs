using System.Diagnostics;
using HookRelay.Core.Options;
using HookRelay.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Shouldly;

namespace HookRelay.IntegrationTests;

public sealed class WorkerStartupTests
{
    private const string StubConnectionString = "Host=localhost;Port=5432;Database=hookrelay_stub;Username=hookrelay;Password=hookrelay";

    [Fact]
    public async Task StartAsync_WithValidConfiguration_StartsAndStopsCleanly()
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["OpenTelemetry:ServiceName"] = "HookRelay.Worker.Test",
            ["Database:ConnectionString"] = StubConnectionString
        });
        using var host = builder.Build();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var source = new ActivitySource("HookRelay");

        await host.StartAsync(cts.Token);
        var tracerProvider = host.Services.GetRequiredService<TracerProvider>();
        var meterProvider = host.Services.GetRequiredService<MeterProvider>();
        using var activity = source.StartActivity("worker-probe");
        await host.StopAsync(cts.Token);

        tracerProvider.ShouldNotBeNull();
        meterProvider.ShouldNotBeNull();
        activity.ShouldNotBeNull();
    }

    [Fact]
    public async Task StartAsync_WithOtlpExporterEnabled_BuildsOpenTelemetryProviders()
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "true",
            ["OpenTelemetry:OtlpEndpoint"] = "http://localhost:4319",
            ["Database:ConnectionString"] = StubConnectionString
        });
        using var host = builder.Build();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await host.StartAsync(cts.Token);
        var otelOptions = host.Services.GetRequiredService<IOptions<OpenTelemetryOptions>>().Value;
        var tracerProvider = host.Services.GetRequiredService<TracerProvider>();
        var meterProvider = host.Services.GetRequiredService<MeterProvider>();
        await host.StopAsync(cts.Token);

        otelOptions.EnableOtlpExporter.ShouldBeTrue();
        otelOptions.OtlpEndpoint.ShouldBe("http://localhost:4319");
        tracerProvider.ShouldNotBeNull();
        meterProvider.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("not-a-valid-url")]
    [InlineData("ftp://localhost:4317")]
    public async Task StartAsync_InvalidOtlpEndpoint_ThrowsOptionsValidationException(string endpoint)
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["OpenTelemetry:OtlpEndpoint"] = endpoint,
            ["Database:ConnectionString"] = StubConnectionString
        });
        using var host = builder.Build();

        await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Fact]
    public async Task StartAsync_EmptyServiceName_ThrowsOptionsValidationException()
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["OpenTelemetry:ServiceName"] = string.Empty,
            ["Database:ConnectionString"] = StubConnectionString
        });
        using var host = builder.Build();

        await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("3601")]
    public async Task StartAsync_InvalidHeartbeatInterval_ThrowsOptionsValidationException(string intervalSeconds)
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Worker:HeartbeatIntervalSeconds"] = intervalSeconds,
            ["Database:ConnectionString"] = StubConnectionString
        });
        using var host = builder.Build();

        await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Fact]
    public async Task StartAsync_MissingDatabaseConnectionString_ThrowsOptionsValidationException()
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = string.Empty
        });
        using var host = builder.Build();

        await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Fact]
    public async Task StartAsync_InvalidClaimPollInterval_ThrowsOptionsValidationException()
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = StubConnectionString,
            ["Worker:ClaimPollIntervalMilliseconds"] = "5"
        });
        using var host = builder.Build();

        await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Theory]
    [InlineData("Circuit:CooldownSeconds", "10")]
    [InlineData("Retention:Days", "0")]
    [InlineData("Worker:ProbePollIntervalMilliseconds", "10")]
    [InlineData("Worker:ShutdownDrainTimeoutSeconds", "0")]
    [InlineData("Worker:QueueMetricsIntervalSeconds", "0")]
    [InlineData("Worker:HealthUrl", "ftp://localhost:8081")]
    [InlineData("DataProtection:KeysPath", "   ")]
    [InlineData("DataProtection:RequireKeysPath", "true")]
    [InlineData("Database:HealthCheckTimeoutSeconds", "0")]
    public async Task StartAsync_InvalidStageFourAndFiveOptions_ThrowsOptionsValidationException(string key, string value)
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = StubConnectionString,
            [key] = value
        });
        using var host = builder.Build();

        await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Fact]
    public void Build_ConfiguredShutdownDrainTimeoutInMemory_UpdatesHostShutdownTimeout()
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = StubConnectionString,
            ["Worker:ShutdownDrainTimeoutSeconds"] = "90"
        });
        using var host = builder.Build();

        var hostOptions = host.Services.GetRequiredService<IOptions<HostOptions>>().Value;
        hostOptions.ShutdownTimeout.ShouldBe(TimeSpan.FromSeconds(100));
    }

    [Fact]
    public void Build_ConfiguredShutdownDrainTimeoutViaConfigureDelegate_UpdatesHostShutdownTimeout()
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = StubConnectionString
        });
        builder.Services.Configure<WorkerOptions>(o => o.ShutdownDrainTimeoutSeconds = 120);
        using var host = builder.Build();

        var hostOptions = host.Services.GetRequiredService<IOptions<HostOptions>>().Value;
        hostOptions.ShutdownTimeout.ShouldBe(TimeSpan.FromSeconds(130));
    }
}
