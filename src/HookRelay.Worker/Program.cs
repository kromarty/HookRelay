using HookRelay.Core.Options;
using HookRelay.Worker;
using Microsoft.Extensions.Options;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Formatting.Compact;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSerilog((services, loggerConfiguration) => loggerConfiguration
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .WriteTo.Console(new CompactJsonFormatter()));

builder.Services.AddSingleton(TimeProvider.System);

builder.Services
    .AddOptionsWithValidateOnStart<OpenTelemetryOptions>()
    .BindConfiguration(OpenTelemetryOptions.SectionName)
    .ValidateDataAnnotations();

builder.Services
    .AddOptionsWithValidateOnStart<WorkerOptions>()
    .BindConfiguration(WorkerOptions.SectionName)
    .ValidateDataAnnotations();

builder.Services
    .AddOptions<OtlpExporterOptions>()
    .Configure<IOptions<OpenTelemetryOptions>>((exporter, otel) =>
    {
        if (Uri.TryCreate(otel.Value.OtlpEndpoint, UriKind.Absolute, out var endpoint))
        {
            exporter.Endpoint = endpoint;
        }
    });

var serviceName = builder.Configuration
    .GetSection(OpenTelemetryOptions.SectionName)
    .GetValue<string>(nameof(OpenTelemetryOptions.ServiceName)) ?? "HookRelay";

builder.Services
    .AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(serviceName))
    .WithTracing(tracing =>
    {
        tracing
            .AddSource("HookRelay")
            .AddHttpClientInstrumentation()
            .AddOtlpExporter();
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddMeter("HookRelay")
            .AddHttpClientInstrumentation()
            .AddOtlpExporter();
    });

builder.Services.AddHostedService<HeartbeatWorker>();

var host = builder.Build();
await host.RunAsync();
