using HookRelay.Api.Auth;
using HookRelay.Api.Endpoints;
using HookRelay.Api.Hosting;
using HookRelay.Api.Observability;
using HookRelay.Core.Options;
using HookRelay.Infrastructure;
using HookRelay.Infrastructure.Observability;
using HookRelay.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Scalar.AspNetCore;
using Serilog;

namespace HookRelay.Api;

public static partial class ApiHost
{
    public static WebApplicationBuilder CreateBuilder(string[]? args = null)
    {
        var builder = WebApplication.CreateBuilder(args ?? []);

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
            .AddOptionsWithValidateOnStart<DatabaseOptions>()
            .BindConfiguration(DatabaseOptions.SectionName)
            .ValidateDataAnnotations();

        builder.Services
            .AddOptionsWithValidateOnStart<AdminOptions>()
            .BindConfiguration(AdminOptions.SectionName)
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
            .AddOptionsWithValidateOnStart<DataProtectionKeysOptions>()
            .BindConfiguration(DataProtectionKeysOptions.SectionName)
            .ValidateDataAnnotations();

        builder.Services.AddHookRelayDataProtection();
        builder.Services.AddProblemDetails();
        builder.Services.AddHookRelayInfrastructure();
        builder.Services.AddHostedService<DatabaseMigrationHostedService>();

        builder.Services
            .AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationHandler.SchemeName,
                _ => { });

        builder.Services.AddAuthorization();

        builder.Services
            .AddOpenTelemetry()
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(HookRelayTelemetry.ActivitySourceName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation();
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(HookRelayTelemetry.MeterName)
                    .AddAspNetCoreInstrumentation();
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

        builder.Services.AddOpenApi();
        builder.Services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>("postgresql", tags: ["ready"]);

        return builder;
    }

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var app = builder.Build();

        app.UseExceptionHandler(exceptionApp =>
        {
            exceptionApp.Run(async context =>
            {
                var feature = context.Features.Get<IExceptionHandlerFeature>();
                var problemDetailsService = context.RequestServices.GetRequiredService<IProblemDetailsService>();

                if (feature?.Error is BadHttpRequestException badHttpRequestException)
                {
                    var statusCode = badHttpRequestException.StatusCode;
                    var (type, title, detail) = MapBadHttpRequestProblem(statusCode);
                    context.Response.StatusCode = statusCode;

                    await problemDetailsService.WriteAsync(new ProblemDetailsContext
                    {
                        HttpContext = context,
                        ProblemDetails = new ProblemDetails
                        {
                            Type = type,
                            Title = title,
                            Status = statusCode,
                            Detail = detail
                        }
                    });
                    return;
                }

                if (feature?.Error is not null)
                {
                    var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
                    UnhandledException(logger, feature.Error);
                }

                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await problemDetailsService.WriteAsync(new ProblemDetailsContext
                {
                    HttpContext = context,
                    ProblemDetails = new ProblemDetails
                    {
                        Type = "https://tools.ietf.org/html/rfc9110#section-15.6.1",
                        Title = "Internal Server Error",
                        Status = StatusCodes.Status500InternalServerError,
                        Detail = "An unexpected error occurred."
                    }
                });
            });
        });

        app.UseStatusCodePages();

        app.UseAuthentication();
        app.UseAuthorization();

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

        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("ready")
        });

        app.MapAdminEndpoints();
        app.MapApiKeyEndpoints();
        app.MapWebhookEndpoints();
        app.MapEventEndpoints();
        app.MapDeliveryEndpoints();

        return app;
    }

    private static (string Type, string Title, string Detail) MapBadHttpRequestProblem(int statusCode)
    {
        return statusCode switch
        {
            StatusCodes.Status400BadRequest => (
                "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                "Bad Request",
                "The request payload or parameters could not be parsed."),
            StatusCodes.Status405MethodNotAllowed => (
                "https://tools.ietf.org/html/rfc9110#section-15.5.6",
                "Method Not Allowed",
                "The HTTP method is not allowed for this resource."),
            StatusCodes.Status413PayloadTooLarge => (
                "https://tools.ietf.org/html/rfc9110#section-15.5.14",
                "Payload Too Large",
                "The request body exceeds the maximum allowed size."),
            StatusCodes.Status415UnsupportedMediaType => (
                "https://tools.ietf.org/html/rfc9110#section-15.5.16",
                "Unsupported Media Type",
                "The request Content-Type is not supported. Use application/json."),
            _ => (
                "https://tools.ietf.org/html/rfc9110#section-15.5",
                ReasonPhrases.GetReasonPhrase(statusCode) is { Length: > 0 } phrase ? phrase : "Bad Request",
                "The request could not be processed.")
        };
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled exception while processing HTTP request")]
    private static partial void UnhandledException(Microsoft.Extensions.Logging.ILogger logger, Exception exception);
}

