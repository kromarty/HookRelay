using HookRelay.Core.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace HookRelay.Worker;

public sealed partial class WorkerHealthServer : IHostedService, IAsyncDisposable
{
    private readonly HealthCheckService _healthCheckService;
    private readonly IOptions<WorkerOptions> _workerOptions;
    private readonly ILogger<WorkerHealthServer> _logger;
    private WebApplication? _app;

    public WorkerHealthServer(
        HealthCheckService healthCheckService,
        IOptions<WorkerOptions> workerOptions,
        ILogger<WorkerHealthServer> logger)
    {
        ArgumentNullException.ThrowIfNull(healthCheckService);
        ArgumentNullException.ThrowIfNull(workerOptions);
        ArgumentNullException.ThrowIfNull(logger);

        _healthCheckService = healthCheckService;
        _workerOptions = workerOptions;
        _logger = logger;
    }

    public Uri? ListeningAddress { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var healthUrl = _workerOptions.Value.HealthUrl;
        if (string.IsNullOrWhiteSpace(healthUrl))
        {
            return;
        }

        var trimmedUrl = healthUrl.Trim();
        var webBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = []
        });
        webBuilder.Logging.ClearProviders();
        webBuilder.WebHost.UseUrls(trimmedUrl);

        var app = webBuilder.Build();
        app.MapGet("/health/live", async (CancellationToken ct) =>
        {
            var report = await _healthCheckService.CheckHealthAsync(_ => false, ct);
            return ToHealthResult(report);
        });

        app.MapGet("/health/ready", async (CancellationToken ct) =>
        {
            var report = await _healthCheckService.CheckHealthAsync(
                registration => registration.Tags.Contains("ready"),
                ct);
            return ToHealthResult(report);
        });

        try
        {
            await app.StartAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogHealthServerStartFailed(_logger, trimmedUrl, ex);
            await app.DisposeAsync();
            throw;
        }

        _app = app;

        var boundAddress = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()?
            .Addresses
            .FirstOrDefault();

        if (Uri.TryCreate(boundAddress, UriKind.Absolute, out var uri))
        {
            ListeningAddress = uri;
        }

        LogHealthServerStarted(_logger, boundAddress ?? trimmedUrl);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_app is not null)
        {
            await _app.StopAsync(cancellationToken);
            await _app.DisposeAsync();
            _app = null;
            ListeningAddress = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
            _app = null;
            ListeningAddress = null;
        }
    }

    private static IResult ToHealthResult(HealthReport report)
    {
        var statusCode = report.Status == HealthStatus.Unhealthy
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status200OK;

        return Results.Text(report.Status.ToString(), "text/plain", statusCode: statusCode);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Worker health endpoint server listening on {HealthUrl}")]
    private static partial void LogHealthServerStarted(ILogger logger, string healthUrl);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Failed to start worker health endpoint server on {HealthUrl}")]
    private static partial void LogHealthServerStartFailed(ILogger logger, string healthUrl, Exception exception);
}
