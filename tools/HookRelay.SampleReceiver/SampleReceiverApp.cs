using HookRelay.Verification;
using Microsoft.Extensions.Options;

namespace HookRelay.SampleReceiver;

public static partial class SampleReceiverApp
{
    private const int MaxBodyBytes = 1_048_576;

    public static WebApplicationBuilder CreateBuilder(string[]? args = null)
    {
        var builder = WebApplication.CreateBuilder(args ?? []);

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<Func<double>>(Random.Shared.NextDouble);

        builder.Services
            .AddOptionsWithValidateOnStart<SampleReceiverOptions>()
            .BindConfiguration(SampleReceiverOptions.SectionName)
            .ValidateDataAnnotations();

        return builder;
    }

    public static WebApplication MapEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapPost("/webhook", HandleWebhookAsync);

        return app;
    }

    private static async Task<IResult> HandleWebhookAsync(
        HttpContext httpContext,
        IOptionsSnapshot<SampleReceiverOptions> optionsSnapshot,
        TimeProvider timeProvider,
        Func<double> nextRandom,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("HookRelay.SampleReceiver");
        var options = optionsSnapshot.Value;

        if (httpContext.Request.ContentLength > MaxBodyBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        byte[] rawBody;
        using (var buffer = new MemoryStream())
        {
            var chunk = new byte[4096];
            var totalRead = 0;

            while (true)
            {
                var read = await httpContext.Request.Body.ReadAsync(chunk.AsMemory(), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > MaxBodyBytes)
                {
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                }

                buffer.Write(chunk, 0, read);
            }

            rawBody = buffer.ToArray();
        }

        var deliveryId = httpContext.Request.Headers[HookRelayHeaders.Id].FirstOrDefault();
        var eventId = httpContext.Request.Headers[HookRelayHeaders.EventId].FirstOrDefault();
        var timestamp = httpContext.Request.Headers[HookRelayHeaders.Timestamp].FirstOrDefault();
        var signature = httpContext.Request.Headers[HookRelayHeaders.Signature].FirstOrDefault();
        var attempt = httpContext.Request.Headers[HookRelayHeaders.Attempt].FirstOrDefault();

        var signatureVerified = false;
        if (!string.IsNullOrWhiteSpace(options.SigningSecret))
        {
            var verified = WebhookVerifier.Verify(
                options.SigningSecret,
                deliveryId,
                timestamp,
                rawBody,
                signature,
                TimeSpan.FromSeconds(options.TimestampToleranceSeconds),
                timeProvider);

            if (!verified)
            {
                LogSignatureRejected(logger, deliveryId, eventId, attempt);
                return Results.Unauthorized();
            }

            signatureVerified = true;
        }
        else
        {
            LogUnsignedRequestAccepted(logger, deliveryId, eventId, attempt);
        }

        if (options.FixedDelayMilliseconds > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(options.FixedDelayMilliseconds), timeProvider, cancellationToken);
        }

        var roll = nextRandom();
        if (options.TimeoutRate > 0.0 && roll < options.TimeoutRate)
        {
            LogChaosTimeout(logger, deliveryId, eventId, attempt, options.TimeoutDelayMilliseconds);
            if (options.TimeoutDelayMilliseconds > 0)
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(options.TimeoutDelayMilliseconds),
                    timeProvider,
                    cancellationToken);
            }

            return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
        }

        if (options.FailureRate > 0.0 && roll < options.TimeoutRate + options.FailureRate)
        {
            LogChaosFailure(logger, deliveryId, eventId, attempt);
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }

        LogWebhookAccepted(logger, deliveryId, eventId, attempt, signatureVerified);
        return Results.Ok(new
        {
            received = true,
            deliveryId,
            eventId
        });
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Rejected webhook delivery {DeliveryId} (event {EventId}, attempt {Attempt}) due to invalid signature or expired timestamp")]
    private static partial void LogSignatureRejected(
        ILogger logger,
        string? deliveryId,
        string? eventId,
        string? attempt);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Accepting unsigned webhook delivery {DeliveryId} (event {EventId}, attempt {Attempt}) because AllowUnsigned is enabled")]
    private static partial void LogUnsignedRequestAccepted(
        ILogger logger,
        string? deliveryId,
        string? eventId,
        string? attempt);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Chaos mode delaying webhook delivery {DeliveryId} (event {EventId}, attempt {Attempt}) by {DelayMs}ms")]
    private static partial void LogChaosTimeout(
        ILogger logger,
        string? deliveryId,
        string? eventId,
        string? attempt,
        int delayMs);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Chaos mode returning 500 for webhook delivery {DeliveryId} (event {EventId}, attempt {Attempt})")]
    private static partial void LogChaosFailure(
        ILogger logger,
        string? deliveryId,
        string? eventId,
        string? attempt);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Accepted webhook delivery {DeliveryId} (event {EventId}, attempt {Attempt}, verified={Verified})")]
    private static partial void LogWebhookAccepted(
        ILogger logger,
        string? deliveryId,
        string? eventId,
        string? attempt,
        bool verified);
}
