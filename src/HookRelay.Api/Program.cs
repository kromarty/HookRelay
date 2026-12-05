using HookRelay.Core.Options;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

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
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddOtlpExporter();
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddMeter("HookRelay")
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddOtlpExporter();
    });

builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();

var app = builder.Build();

// docs/API.md lists /openapi/v1.json without an environment restriction and marks only /scalar as Development.
app.MapOpenApi();

if (app.Environment.IsDevelopment())
{
    app.MapScalarApiReference();
}

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false
});

app.MapHealthChecks("/health/ready");

await app.RunAsync();

public partial class Program;
