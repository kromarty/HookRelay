using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using HookRelay.Api.Auth;
using HookRelay.Api.Contracts;
using HookRelay.Core.Matching;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace HookRelay.Api.Endpoints;

internal static class EventEndpoints
{
    // Envelope overhead allowance around the payload: eventType (<= 100 chars), JSON property names,
    // braces and whitespace formatting; prevents unbounded buffering while allowing full MaxPayloadBytes payloads.
    private const int RequestEnvelopeOverheadBytes = 16_384;

    public static IEndpointRouteBuilder MapEventEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/events")
            .RequireAuthorization()
            .WithTags("Events");

        group.MapPost("/", IngestEventAsync)
            .Accepts<IngestEventRequest>("application/json")
            .Produces<IngestEventResponse>(StatusCodes.Status202Accepted)
            .Produces<IngestEventResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapGet("/", ListEventsAsync)
            .Produces<PagedResponse<EventSummaryResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/{id:guid}", GetEventAsync)
            .Produces<EventDetailsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult> IngestEventAsync(
        HttpContext httpContext,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKeyHeader,
        ClaimsPrincipal user,
        EventService eventService,
        IOptions<DeliveryOptions> deliveryOptions,
        IOptions<HttpJsonOptions> jsonOptions,
        CancellationToken cancellationToken)
    {
        var maxPayloadBytes = deliveryOptions.Value.MaxPayloadBytes;
        var maxRequestBodyBytes = (long)maxPayloadBytes + RequestEnvelopeOverheadBytes;

        var maxRequestBodyFeature = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxRequestBodyFeature is { IsReadOnly: false })
        {
            maxRequestBodyFeature.MaxRequestBodySize = maxRequestBodyBytes;
        }

        if (httpContext.Request.ContentLength > maxRequestBodyBytes)
        {
            return ProblemResults.PayloadTooLarge(
                $"Request body exceeds the maximum allowed size for a {maxPayloadBytes}-byte payload.");
        }

        if (!httpContext.Request.HasJsonContentType())
        {
            return ProblemResults.UnsupportedMediaType(
                "The request Content-Type is not supported. Use application/json.");
        }

        IngestEventRequest? request;
        try
        {
            await using var boundedStream = new BoundedReadStream(httpContext.Request.Body, maxRequestBodyBytes);
            request = await JsonSerializer.DeserializeAsync<IngestEventRequest>(
                boundedStream,
                jsonOptions.Value.SerializerOptions,
                cancellationToken);
        }
        catch (RequestBodyTooLargeException)
        {
            return ProblemResults.PayloadTooLarge(
                $"Request body exceeds the maximum allowed size for a {maxPayloadBytes}-byte payload.");
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return ProblemResults.PayloadTooLarge(
                $"Request body exceeds the maximum allowed size for a {maxPayloadBytes}-byte payload.");
        }
        catch (BadHttpRequestException)
        {
            return ProblemResults.BadRequest("The request payload could not be parsed.");
        }
        catch (JsonException)
        {
            return ProblemResults.BadRequest("The request body contains invalid JSON.");
        }

        if (request is null)
        {
            return ProblemResults.BadRequest("Request body is required.");
        }

        string? idempotencyKey = idempotencyKeyHeader;
        if (httpContext.Request.Headers.TryGetValue("Idempotency-Key", out var idempotencyValues))
        {
            if (idempotencyValues.Count > 1)
            {
                return ProblemResults.BadRequest("Multiple Idempotency-Key headers are not allowed.");
            }

            idempotencyKey = idempotencyValues[0];
        }

        var traceparent = Activity.Current?.Id
            ?? httpContext.Request.Headers[HeaderNames.TraceParent].FirstOrDefault();

        var tenantId = user.GetTenantId();
        var outcome = await eventService.IngestEventAsync(
            tenantId,
            new IngestEventInput(request.EventType, request.Payload, idempotencyKey, traceparent),
            cancellationToken);

        switch (outcome.Status)
        {
            case IngestEventStatus.PayloadTooLarge:
                var detail = outcome.Validation?.Errors.Values.FirstOrDefault()?.FirstOrDefault()
                    ?? $"Payload size must not exceed {maxPayloadBytes} bytes.";
                return ProblemResults.PayloadTooLarge(detail);

            case IngestEventStatus.ValidationFailed:
                return ProblemResults.ValidationError(outcome.Validation!.Errors);

            case IngestEventStatus.Succeeded:
                var response = EventContractMappings.ToIngestResponse(outcome.Result!);
                if (outcome.Result!.Replayed)
                {
                    httpContext.Response.Headers["Idempotent-Replayed"] = "true";
                    return Results.Ok(response);
                }

                return Results.Accepted($"/v1/events/{response.EventId}", response);

            default:
                throw new InvalidOperationException($"Unexpected event ingestion status: {outcome.Status}.");
        }
    }

    private static async Task<IResult> ListEventsAsync(
        int? limit,
        string? cursor,
        string? eventType,
        DateTimeOffset? from,
        DateTimeOffset? to,
        ClaimsPrincipal user,
        EventService eventService,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = limit ?? CursorPagination.DefaultLimit;
        if (!CursorPagination.IsValidLimit(effectiveLimit))
        {
            return ProblemResults.BadRequest(
                $"Query parameter 'limit' must be between 1 and {CursorPagination.MaxLimit}.");
        }

        Guid? cursorId = null;
        if (cursor is not null)
        {
            if (!CursorPagination.TryDecodeCursor(cursor, out var decoded))
            {
                return ProblemResults.BadRequest("Query parameter 'cursor' is invalid.");
            }

            cursorId = decoded;
        }

        if (eventType is not null && !EventTypeMatcher.IsValidEventType(eventType))
        {
            return ProblemResults.BadRequest("Query parameter 'eventType' is invalid.");
        }

        if (from.HasValue && to.HasValue && from.Value > to.Value)
        {
            return ProblemResults.BadRequest("Query parameter 'from' must not be greater than 'to'.");
        }

        var tenantId = user.GetTenantId();
        var page = await eventService.ListEventsAsync(
            tenantId,
            new EventListFilter(eventType, from, to),
            effectiveLimit,
            cursorId,
            cancellationToken);

        var items = page.Items
            .Select(EventContractMappings.ToSummaryResponse)
            .ToList();

        return Results.Ok(new PagedResponse<EventSummaryResponse>(items, page.NextCursor));
    }

    private static async Task<IResult> GetEventAsync(
        Guid id,
        ClaimsPrincipal user,
        EventService eventService,
        CancellationToken cancellationToken)
    {
        var tenantId = user.GetTenantId();
        var item = await eventService.GetEventAsync(tenantId, id, cancellationToken);
        if (item is null)
        {
            return ProblemResults.NotFound("Event was not found.");
        }

        return Results.Ok(EventContractMappings.ToDetailsResponse(item));
    }

    private sealed class RequestBodyTooLargeException : Exception;

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _totalBytesRead;

        public BoundedReadStream(Stream inner, long maxBytes)
        {
            _inner = inner;
            _maxBytes = maxBytes;
        }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _totalBytesRead;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = _maxBytes - _totalBytesRead;
            var toRead = (int)Math.Min(count, remaining + 1);
            var read = _inner.Read(buffer, offset, toRead);
            _totalBytesRead += read;
            if (_totalBytesRead > _maxBytes)
            {
                throw new RequestBodyTooLargeException();
            }

            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var remaining = _maxBytes - _totalBytesRead;
            var toRead = (int)Math.Min(buffer.Length, remaining + 1);
            var read = await _inner.ReadAsync(buffer[..toRead], cancellationToken);
            _totalBytesRead += read;
            if (_totalBytesRead > _maxBytes)
            {
                throw new RequestBodyTooLargeException();
            }

            return read;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
