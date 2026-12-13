using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Observability;
using HookRelay.Infrastructure.Security;
using HookRelay.Verification;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HookRelay.Infrastructure.Deliveries;

public sealed partial class WebhookSender
{
    public const string HttpClientName = "HookRelay.WebhookSender";
    public const int MaxResponseReadBytes = 65_536;
    public const int MaxResponseSnippetBytes = 1024;
    private const int MaxErrorLength = 500;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<DeliveryOptions> _deliveryOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WebhookSender> _logger;

    public WebhookSender(
        IHttpClientFactory httpClientFactory,
        IOptions<DeliveryOptions> deliveryOptions,
        TimeProvider timeProvider,
        ILogger<WebhookSender> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(deliveryOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClientFactory = httpClientFactory;
        _deliveryOptions = deliveryOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<DeliveryAttemptResult> SendAsync(
        ClaimedDelivery delivery,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);

        var startedAt = _timeProvider.GetUtcNow();

        Activity? deliveryActivity;
        if (!string.IsNullOrWhiteSpace(delivery.Traceparent) &&
            ActivityContext.TryParse(delivery.Traceparent, null, out var parentContext))
        {
            deliveryActivity = HookRelayTelemetry.ActivitySource.StartActivity(
                "deliver",
                ActivityKind.Internal,
                parentContext,
                links: [new ActivityLink(parentContext)]);
        }
        else
        {
            deliveryActivity = HookRelayTelemetry.ActivitySource.StartActivity("deliver", ActivityKind.Internal);
        }

        using var activityScope = deliveryActivity;
        deliveryActivity?.SetTag("hookrelay.delivery.attempt", delivery.AttemptCount);

        if (delivery.PreparationError is not null || delivery.SigningSecrets.Count == 0)
        {
            return RecordAttemptTelemetry(
                deliveryActivity,
                new DeliveryAttemptResult(
                    DeliveryOutcomeKind.InternalError,
                    startedAt,
                    0,
                    null,
                    TruncateError(delivery.PreparationError ?? "No signing secrets available for endpoint."),
                    null));
        }

        var options = _deliveryOptions.Value;
        var deliveryIdText = delivery.DeliveryId.ToString("D");
        var eventIdText = delivery.EventId.ToString("D");
        var timestamp = startedAt.ToUnixTimeSeconds();
        var bodyBytes = BuildEnvelopeBytes(delivery);
        var signature = WebhookSigner.Sign(delivery.SigningSecrets, deliveryIdText, timestamp, bodyBytes);

        using var request = new HttpRequestMessage(HttpMethod.Post, delivery.TargetUri);
        request.Content = new ByteArrayContent(bodyBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.UserAgent.ParseAdd(HookRelayHeaders.UserAgent);
        request.Headers.TryAddWithoutValidation(HookRelayHeaders.Id, deliveryIdText);
        request.Headers.TryAddWithoutValidation(HookRelayHeaders.EventId, eventIdText);
        request.Headers.TryAddWithoutValidation(
            HookRelayHeaders.Timestamp,
            timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation(
            HookRelayHeaders.Attempt,
            delivery.AttemptCount.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation(HookRelayHeaders.Signature, signature);

        if (deliveryActivity is null && !string.IsNullOrWhiteSpace(delivery.Traceparent))
        {
            request.Headers.TryAddWithoutValidation("traceparent", delivery.Traceparent);
        }

        var client = _httpClientFactory.CreateClient(HttpClientName);
        var startTick = _timeProvider.GetTimestamp();

        using var timeoutCts = new CancellationTokenSource(
            TimeSpan.FromSeconds(options.RequestTimeoutSeconds),
            _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                linkedCts.Token);

            var snippetLimit = Math.Min(options.ResponseSnippetBytes, MaxResponseSnippetBytes);
            var snippet = await ReadSnippetAsync(response.Content, snippetLimit, linkedCts.Token);
            var durationMs = GetElapsedMilliseconds(startTick);
            var statusCode = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
            {
                return RecordAttemptTelemetry(
                    deliveryActivity,
                    new DeliveryAttemptResult(
                        DeliveryOutcomeKind.Success,
                        startedAt,
                        durationMs,
                        statusCode,
                        null,
                        snippet));
            }

            var retryAfterDelay = ExtractRetryAfterDelay(statusCode, response.Headers.RetryAfter);

            return RecordAttemptTelemetry(
                deliveryActivity,
                new DeliveryAttemptResult(
                    DeliveryOutcomeKind.HttpError,
                    startedAt,
                    durationMs,
                    statusCode,
                    null,
                    snippet,
                    retryAfterDelay));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            FindSsrfBlockedException(ex) is { } ssrfBlockedException)
        {
            var durationMs = GetElapsedMilliseconds(startTick);
            LogDeliveryBlocked(_logger, delivery.DeliveryId, delivery.EndpointId, delivery.AttemptCount, ssrfBlockedException);

            return RecordAttemptTelemetry(
                deliveryActivity,
                new DeliveryAttemptResult(
                    DeliveryOutcomeKind.Blocked,
                    startedAt,
                    durationMs,
                    null,
                    TruncateError(ssrfBlockedException.Message),
                    null));
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested &&
            (ex is OperationCanceledException || ex.InnerException is OperationCanceledException))
        {
            deliveryActivity?.SetTag("hookrelay.delivery.outcome", "cancelled");
            deliveryActivity?.SetStatus(ActivityStatusCode.Error, "Delivery send was cancelled.");

            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new OperationCanceledException("Delivery send was cancelled.", ex, cancellationToken);
        }
        catch (Exception) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var durationMs = GetElapsedMilliseconds(startTick);
            LogDeliveryTimedOut(_logger, delivery.DeliveryId, delivery.EndpointId, delivery.AttemptCount, durationMs);

            return RecordAttemptTelemetry(
                deliveryActivity,
                new DeliveryAttemptResult(
                    DeliveryOutcomeKind.Timeout,
                    startedAt,
                    durationMs,
                    null,
                    "Request timed out.",
                    null));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested)
        {
            var durationMs = GetElapsedMilliseconds(startTick);
            LogDeliveryNetworkError(_logger, delivery.DeliveryId, delivery.EndpointId, delivery.AttemptCount, ex);

            return RecordAttemptTelemetry(
                deliveryActivity,
                new DeliveryAttemptResult(
                    DeliveryOutcomeKind.Network,
                    startedAt,
                    durationMs,
                    null,
                    TruncateError(ex.Message),
                    null));
        }
    }

    internal static byte[] BuildEnvelopeBytes(ClaimedDelivery delivery)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);

        writer.WriteStartObject();
        writer.WriteString("id", delivery.EventId.ToString("D"));
        writer.WriteString("type", delivery.EventType);
        writer.WriteString("createdAt", delivery.EventCreatedAt.ToUniversalTime());
        writer.WritePropertyName("data");

        using (var payloadDocument = JsonDocument.Parse(delivery.PayloadJson))
        {
            payloadDocument.RootElement.WriteTo(writer);
        }

        writer.WriteEndObject();
        writer.Flush();

        return buffer.WrittenSpan.ToArray();
    }

    public static string? TruncateError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return null;
        }

        var sanitized = error.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        if (sanitized.Length == 0)
        {
            return null;
        }

        return sanitized.Length <= MaxErrorLength
            ? sanitized
            : sanitized[..MaxErrorLength];
    }

    private static DeliveryAttemptResult RecordAttemptTelemetry(Activity? activity, DeliveryAttemptResult result)
    {
        HookRelayTelemetry.RecordDeliveryAttempt(result.Outcome, result.StatusCode, result.DurationMs);
        if (activity is not null)
        {
            var outcomeText = HookRelayTelemetry.FormatOutcome(result.Outcome);
            activity.SetTag("hookrelay.delivery.outcome", outcomeText);
            if (result.StatusCode.HasValue)
            {
                activity.SetTag("http.response.status_code", result.StatusCode.Value);
            }

            if (result.Outcome != DeliveryOutcomeKind.Success)
            {
                var description = result.Error
                    ?? (result.StatusCode.HasValue ? $"HTTP {result.StatusCode.Value}" : outcomeText);
                activity.SetStatus(ActivityStatusCode.Error, description);
            }
        }

        return result;
    }

    private TimeSpan? ExtractRetryAfterDelay(int statusCode, RetryConditionHeaderValue? retryAfter)
    {
        if (statusCode is not (429 or 503) || retryAfter is null)
        {
            return null;
        }

        TimeSpan? delay = null;
        if (retryAfter.Delta.HasValue)
        {
            delay = retryAfter.Delta.Value;
        }
        else if (retryAfter.Date.HasValue)
        {
            delay = retryAfter.Date.Value - _timeProvider.GetUtcNow();
        }

        return delay.HasValue && delay.Value > TimeSpan.Zero
            ? delay.Value
            : null;
    }

    private static SsrfBlockedException? FindSsrfBlockedException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SsrfBlockedException ssrfException)
            {
                return ssrfException;
            }
        }

        return null;
    }

    private int GetElapsedMilliseconds(long startTick)
    {
        var elapsed = _timeProvider.GetElapsedTime(startTick);
        return (int)Math.Clamp(Math.Round(elapsed.TotalMilliseconds), 0, int.MaxValue);
    }

    private static async Task<string?> ReadSnippetAsync(
        HttpContent content,
        int snippetByteLimit,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);

        var readBuffer = ArrayPool<byte>.Shared.Rent(4096);
        var snippetBuffer = new byte[snippetByteLimit];
        var snippetLength = 0;
        var totalRead = 0;
        var reachedStreamEnd = false;

        try
        {
            while (totalRead < MaxResponseReadBytes)
            {
                var toRead = Math.Min(readBuffer.Length, MaxResponseReadBytes - totalRead);
                var bytesRead = await stream.ReadAsync(readBuffer.AsMemory(0, toRead), cancellationToken);
                if (bytesRead == 0)
                {
                    reachedStreamEnd = true;
                    break;
                }

                if (snippetLength < snippetByteLimit)
                {
                    var copyCount = Math.Min(bytesRead, snippetByteLimit - snippetLength);
                    readBuffer.AsSpan(0, copyCount).CopyTo(snippetBuffer.AsSpan(snippetLength));
                    snippetLength += copyCount;
                }

                totalRead += bytesRead;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
        }

        if (snippetLength == 0)
        {
            return null;
        }

        var flushTrailingBytes = reachedStreamEnd && totalRead <= snippetByteLimit;
        var decoder = Encoding.UTF8.GetDecoder();
        var charBuffer = new char[Encoding.UTF8.GetMaxCharCount(snippetLength)];
        var charCount = decoder.GetChars(
            snippetBuffer.AsSpan(0, snippetLength),
            charBuffer,
            flush: flushTrailingBytes);

        if (charCount == 0)
        {
            return null;
        }

        var text = new string(charBuffer, 0, charCount)
            .Replace("\0", string.Empty, StringComparison.Ordinal);

        if (text.Length == 0)
        {
            return null;
        }

        return text.Length <= MaxResponseSnippetBytes
            ? text
            : text[..MaxResponseSnippetBytes];
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Delivery {DeliveryId} to endpoint {EndpointId} timed out on attempt {AttemptCount} after {DurationMs}ms")]
    private static partial void LogDeliveryTimedOut(
        ILogger logger,
        Guid deliveryId,
        Guid endpointId,
        int attemptCount,
        int durationMs);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Delivery {DeliveryId} to endpoint {EndpointId} failed with network error on attempt {AttemptCount}")]
    private static partial void LogDeliveryNetworkError(
        ILogger logger,
        Guid deliveryId,
        Guid endpointId,
        int attemptCount,
        Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Delivery {DeliveryId} to endpoint {EndpointId} was blocked by SSRF guard on attempt {AttemptCount}")]
    private static partial void LogDeliveryBlocked(
        ILogger logger,
        Guid deliveryId,
        Guid endpointId,
        int attemptCount,
        Exception exception);
}
