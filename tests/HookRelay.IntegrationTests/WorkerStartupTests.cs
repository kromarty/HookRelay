using System.Diagnostics;
using HookRelay.Core.Options;
using HookRelay.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Shouldly;

namespace HookRelay.IntegrationTests;

public sealed class WorkerStartupTests
{
    [Fact]
    public async Task StartAsync_WithValidConfiguration_StartsAndStopsCleanly()
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["OpenTelemetry:ServiceName"] = "HookRelay.Worker.Test"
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
            ["OpenTelemetry:OtlpEndpoint"] = "http://localhost:4319"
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
            ["OpenTelemetry:OtlpEndpoint"] = endpoint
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
            ["OpenTelemetry:ServiceName"] = string.Empty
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
            ["Worker:HeartbeatIntervalSeconds"] = intervalSeconds
        });
        using var host = builder.Build();

        await Should.ThrowAsync<OptionsValidationException>(() => host.StartAsync());
    }
}
