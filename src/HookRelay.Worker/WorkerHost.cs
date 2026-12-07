using HookRelay.Core.Options;
using HookRelay.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Formatting.Compact;

namespace HookRelay.Worker;

public static class WorkerHost
{
    public static HostApplicationBuilder CreateBuilder(string[]? args = null)
    {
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
            .AddOptionsWithValidateOnStart<DatabaseOptions>()
            .BindConfiguration(DatabaseOptions.SectionName)
            .ValidateDataAnnotations();

        builder.Services
            .AddOptionsWithValidateOnStart<DeliveryOptions>()
            .BindConfiguration(DeliveryOptions.SectionName)
            .ValidateDataAnnotations();

        builder.Services.AddDataProtection()
            .SetApplicationName("HookRelay");
        builder.Services.AddHookRelayInfrastructure();

        builder.Services
            .AddOpenTelemetry()
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource("HookRelay")
                    .AddHttpClientInstrumentation();
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter("HookRelay")
                    .AddHttpClientInstrumentation();
            });

        builder.Services.ConfigureOpenTelemetryTracerProvider((sp, tracing) =>
        {
            var otelOptions = sp.GetRequiredService<IOptions<OpenTelemetryOptions>>().Value;
            tracing.ConfigureResource(resource => resource.AddService(otelOptions.ServiceName));

            if (otelOptions.EnableOtlpExporter)
            {
                var exporterOptions = new OtlpExporterOptions
                {
                    Endpoint = new Uri(otelOptions.OtlpEndpoint, UriKind.Absolute)
                };
                tracing.AddProcessor(new BatchActivityExportProcessor(new OtlpTraceExporter(exporterOptions)));
            }
        });

        builder.Services.ConfigureOpenTelemetryMeterProvider((sp, metrics) =>
        {
            var otelOptions = sp.GetRequiredService<IOptions<OpenTelemetryOptions>>().Value;
            metrics.ConfigureResource(resource => resource.AddService(otelOptions.ServiceName));

            if (otelOptions.EnableOtlpExporter)
            {
                var exporterOptions = new OtlpExporterOptions
                {
                    Endpoint = new Uri(otelOptions.OtlpEndpoint, UriKind.Absolute)
                };
                metrics.AddReader(new PeriodicExportingMetricReader(new OtlpMetricExporter(exporterOptions)));
            }
        });

        builder.Services.AddSingleton<DeliveryDispatcher>();
        builder.Services.AddHostedService<HeartbeatWorker>();
        builder.Services.AddHostedService<DeliveryDispatcherWorker>();

        return builder;
    }
}
