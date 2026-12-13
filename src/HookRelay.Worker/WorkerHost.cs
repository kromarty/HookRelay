using HookRelay.Core.Options;
using HookRelay.Infrastructure;
using HookRelay.Infrastructure.Observability;
using HookRelay.Infrastructure.Security;
using HookRelay.Worker.Observability;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;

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
            .Enrich.With<HookRelayLogEnricher>()
            .WriteTo.Console(new RedactingCompactJsonFormatter()));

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

        builder.Services
            .AddOptionsWithValidateOnStart<CircuitOptions>()
            .BindConfiguration(CircuitOptions.SectionName)
            .ValidateDataAnnotations();

        builder.Services
            .AddOptionsWithValidateOnStart<RetentionOptions>()
            .BindConfiguration(RetentionOptions.SectionName)
            .ValidateDataAnnotations();

        builder.Services
            .AddOptionsWithValidateOnStart<DataProtectionKeysOptions>()
            .BindConfiguration(DataProtectionKeysOptions.SectionName)
            .ValidateDataAnnotations();

        builder.Services.AddHookRelayDataProtection();
        builder.Services.AddHookRelayInfrastructure();

        builder.Services
            .AddHealthChecks()
            .AddCheck<WorkerSchemaHealthCheck>("database_schema", tags: ["ready"]);

        builder.Services
            .AddOpenTelemetry()
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(HookRelayTelemetry.ActivitySourceName)
                    .AddHttpClientInstrumentation();
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(HookRelayTelemetry.MeterName);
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
                tracing.AddProcessor(
                    new EmptyClaimFilterProcessor(
                        new BatchActivityExportProcessor(new OtlpTraceExporter(exporterOptions))));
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

        // Compute HostOptions.ShutdownTimeout lazily after all WorkerOptions configurators run,
        // without triggering WorkerOptions ValidateOnStart during builder.Build() before host.StartAsync().
        builder.Services
            .AddOptions<HostOptions>()
            .Configure<IEnumerable<IConfigureOptions<WorkerOptions>>, IEnumerable<IPostConfigureOptions<WorkerOptions>>>(
                (hostOptions, configures, postConfigures) =>
                {
                    var workerOptions = new WorkerOptions();
                    foreach (var configure in configures)
                    {
                        if (configure is IConfigureNamedOptions<WorkerOptions> named)
                        {
                            named.Configure(Options.DefaultName, workerOptions);
                        }
                        else
                        {
                            configure.Configure(workerOptions);
                        }
                    }

                    foreach (var postConfigure in postConfigures)
                    {
                        postConfigure.PostConfigure(Options.DefaultName, workerOptions);
                    }

                    if (workerOptions.ShutdownDrainTimeoutSeconds is >= 1 and <= 300)
                    {
                        hostOptions.ShutdownTimeout = TimeSpan.FromSeconds(workerOptions.ShutdownDrainTimeoutSeconds + 10);
                    }
                });

        builder.Services.AddSingleton<DatabaseSchemaWaiter>();
        builder.Services.AddSingleton<EndpointConcurrencyLimiter>();
        builder.Services.AddSingleton<DeliveryDispatcher>();
        // Register WorkerHealthServer first so it stops last after DeliveryDispatcherWorker drains in-flight deliveries.
        builder.Services.AddSingleton<WorkerHealthServer>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<WorkerHealthServer>());
        builder.Services.AddHostedService<HeartbeatWorker>();
        builder.Services.AddHostedService<DeliveryDispatcherWorker>();
        builder.Services.AddHostedService<RetentionWorker>();
        builder.Services.AddHostedService<QueueMetricsWorker>();

        return builder;
    }
}
