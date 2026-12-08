using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using HookRelay.Api.Auth;
using HookRelay.Api.Contracts;
using HookRelay.Infrastructure.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace HookRelay.Api.Endpoints;

internal static class EndpointEndpoints
{
    private const int MaxReplayFailedBodyBytes = 4096;
    public static IEndpointRouteBuilder MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/endpoints")
            .RequireAuthorization()
            .WithTags("Endpoints");

        group.MapPost("/", CreateEndpointAsync)
            .Produces<CreateEndpointResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapGet("/", ListEndpointsAsync)
            .Produces<PagedResponse<EndpointSummaryResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/{id:guid}", GetEndpointAsync)
            .Produces<EndpointDetailsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPatch("/{id:guid}", UpdateEndpointAsync)
            .Accepts<UpdateEndpointRequest>("application/json")
            .Produces<EndpointDetailsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapDelete("/{id:guid}", DeleteEndpointAsync)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/rotate-secret", RotateSecretAsync)
            .Produces<RotateEndpointSecretResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/test", SendTestEventAsync)
            .Produces<SendTestEventResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/replay-failed", ReplayFailedAsync)
            .Accepts<ReplayFailedRequest>(isOptional: true, "application/json")
            .Produces<ReplayFailedResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        return app;
    }

    private static async Task<IResult> CreateEndpointAsync(
        CreateEndpointRequest? request,
        ClaimsPrincipal user,
        EndpointService endpointService,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return ProblemResults.BadRequest("Request body is required.");
        }

        var tenantId = user.GetTenantId();
        var input = new CreateEndpointInput(
            request.Url,
            request.Description,
            request.EventTypes,
            request.MaxConcurrency,
            request.Enabled);

        var (result, validation) = await endpointService.CreateEndpointAsync(tenantId, input, cancellationToken);
        if (validation is not null)
        {
            return ProblemResults.ValidationError(validation.Errors);
        }

        var response = EndpointContractMappings.ToCreateResponse(result!.Endpoint, result.Secret);
        return Results.Created($"/v1/endpoints/{result.Endpoint.Id}", response);
    }

    private static async Task<IResult> ListEndpointsAsync(
        int? limit,
        string? cursor,
        ClaimsPrincipal user,
        EndpointService endpointService,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = limit ?? CursorPagination.DefaultLimit;
        if (!CursorPagination.IsValidLimit(effectiveLimit))
        {
            return ProblemResults.BadRequest($"Query parameter 'limit' must be between 1 and {CursorPagination.MaxLimit}.");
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

        var tenantId = user.GetTenantId();
        var page = await endpointService.ListEndpointsAsync(tenantId, effectiveLimit, cursorId, cancellationToken);

        var items = page.Items
            .Select(EndpointContractMappings.ToSummaryResponse)
            .ToList();

        return Results.Ok(new PagedResponse<EndpointSummaryResponse>(items, page.NextCursor));
    }

    private static async Task<IResult> GetEndpointAsync(
        Guid id,
        ClaimsPrincipal user,
        EndpointService endpointService,
        CancellationToken cancellationToken)
    {
        var tenantId = user.GetTenantId();
        var endpoint = await endpointService.GetEndpointAsync(tenantId, id, cancellationToken);
        if (endpoint is null)
        {
            return ProblemResults.NotFound("Endpoint was not found.");
        }

        return Results.Ok(EndpointContractMappings.ToDetailsResponse(endpoint));
    }

    private static async Task<IResult> UpdateEndpointAsync(
        Guid id,
        HttpRequest httpRequest,
        ClaimsPrincipal user,
        EndpointService endpointService,
        CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(httpRequest.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            return ProblemResults.BadRequest("Request body must be valid JSON.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ProblemResults.BadRequest("Request body must be a JSON object.");
            }

            if (!TryParseUpdateInput(document.RootElement, out var input, out var parseError))
            {
                return ProblemResults.BadRequest(parseError!);
            }

            var tenantId = user.GetTenantId();
            var (endpoint, notFound, validation) = await endpointService.UpdateEndpointAsync(
                tenantId,
                id,
                input!,
                cancellationToken);

            if (notFound)
            {
                return ProblemResults.NotFound("Endpoint was not found.");
            }

            if (validation is not null)
            {
                return ProblemResults.ValidationError(validation.Errors);
            }

            return Results.Ok(EndpointContractMappings.ToDetailsResponse(endpoint!));
        }
    }

    private static async Task<IResult> DeleteEndpointAsync(
        Guid id,
        ClaimsPrincipal user,
        EndpointService endpointService,
        CancellationToken cancellationToken)
    {
        var tenantId = user.GetTenantId();
        var deleted = await endpointService.DeleteEndpointAsync(tenantId, id, cancellationToken);
        if (!deleted)
        {
            return ProblemResults.NotFound("Endpoint was not found.");
        }

        return Results.NoContent();
    }

    private static async Task<IResult> RotateSecretAsync(
        Guid id,
        ClaimsPrincipal user,
        EndpointService endpointService,
        CancellationToken cancellationToken)
    {
        var tenantId = user.GetTenantId();
        var result = await endpointService.RotateSecretAsync(tenantId, id, cancellationToken);
        if (result is null)
        {
            return ProblemResults.NotFound("Endpoint was not found.");
        }

        return Results.Ok(new RotateEndpointSecretResponse(
            result.Secret,
            result.PreviousSecretExpiresAt.ToUniversalTime()));
    }

    private static async Task<IResult> SendTestEventAsync(
        Guid id,
        HttpContext httpContext,
        ClaimsPrincipal user,
        EndpointService endpointService,
        CancellationToken cancellationToken)
    {
        var traceparent = Activity.Current?.Id
            ?? httpContext.Request.Headers[HeaderNames.TraceParent].FirstOrDefault();

        var tenantId = user.GetTenantId();
        var result = await endpointService.SendTestEventAsync(tenantId, id, traceparent, cancellationToken);

        return result.Status switch
        {
            SendTestEventStatus.NotFound => ProblemResults.NotFound("Endpoint was not found."),
            SendTestEventStatus.EndpointDisabled => ProblemResults.Forbidden("Endpoint is disabled."),
            SendTestEventStatus.Succeeded => Results.Accepted(
                $"/v1/events/{result.EventId}",
                new SendTestEventResponse(result.EventId!.Value, result.DeliveryId!.Value)),
            _ => throw new InvalidOperationException($"Unexpected test event status: {result.Status}.")
        };
    }

    private static async Task<IResult> ReplayFailedAsync(
        Guid id,
        HttpContext httpContext,
        ClaimsPrincipal user,
        DeliveryReplayService replayService,
        Microsoft.Extensions.Options.IOptions<HttpJsonOptions> jsonOptions,
        CancellationToken cancellationToken)
    {
        var httpRequest = httpContext.Request;
        var maxRequestBodyFeature = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxRequestBodyFeature is { IsReadOnly: false })
        {
            maxRequestBodyFeature.MaxRequestBodySize = MaxReplayFailedBodyBytes;
        }

        if (httpRequest.ContentLength > MaxReplayFailedBodyBytes)
        {
            return ProblemResults.PayloadTooLarge(
                $"Request body exceeds the maximum allowed size of {MaxReplayFailedBodyBytes} bytes.");
        }

        if (httpRequest.ContentType is not null && !httpRequest.HasJsonContentType())
        {
            return ProblemResults.UnsupportedMediaType(
                "The request Content-Type is not supported. Use application/json.");
        }

        using var bufferStream = new MemoryStream();
        try
        {
            await using var boundedStream = new BoundedReadStream(httpRequest.Body, MaxReplayFailedBodyBytes);
            await boundedStream.CopyToAsync(bufferStream, cancellationToken);
        }
        catch (RequestBodyTooLargeException)
        {
            return ProblemResults.PayloadTooLarge(
                $"Request body exceeds the maximum allowed size of {MaxReplayFailedBodyBytes} bytes.");
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return ProblemResults.PayloadTooLarge(
                $"Request body exceeds the maximum allowed size of {MaxReplayFailedBodyBytes} bytes.");
        }
        catch (BadHttpRequestException)
        {
            return ProblemResults.BadRequest("The request body could not be read.");
        }

        DateTimeOffset? from = null;
        DateTimeOffset? to = null;

        if (bufferStream.Length > 0)
        {
            if (!httpRequest.HasJsonContentType())
            {
                return ProblemResults.UnsupportedMediaType(
                    "The request Content-Type is not supported. Use application/json.");
            }

            var payloadBytes = bufferStream.GetBuffer().AsMemory(0, (int)bufferStream.Length);
            try
            {
                using var document = JsonDocument.Parse(payloadBytes);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return ProblemResults.BadRequest("Request body must be a JSON object.");
                }

                var body = document.RootElement.Deserialize<ReplayFailedRequest>(jsonOptions.Value.SerializerOptions);
                if (body is not null)
                {
                    from = body.From;
                    to = body.To;
                }
            }
            catch (JsonException)
            {
                return ProblemResults.BadRequest("Request body must be valid JSON.");
            }
        }

        if (from.HasValue && to.HasValue && from.Value > to.Value)
        {
            return ProblemResults.BadRequest("Parameter 'from' must not be greater than 'to'.");
        }

        var tenantId = user.GetTenantId();
        var result = await replayService.ReplayFailedForEndpointAsync(tenantId, id, from, to, cancellationToken);

        return result.Status switch
        {
            ReplayOutcomeStatus.NotFound => ProblemResults.NotFound("Endpoint was not found."),
            ReplayOutcomeStatus.EndpointDisabled => ProblemResults.Forbidden("Endpoint is disabled."),
            ReplayOutcomeStatus.TooManyDeliveries => ProblemResults.ValidationError(new Dictionary<string, string[]>
            {
                ["period"] = [$"Too many failed deliveries match the filter (maximum {result.MaxAllowed} per request). Narrow the 'from'/'to' time window."]
            }),
            ReplayOutcomeStatus.Succeeded => Results.Accepted(value: new ReplayFailedResponse(result.Replayed)),
            _ => throw new InvalidOperationException($"Unexpected bulk replay outcome: {result.Status}.")
        };
    }

    private static bool TryParseUpdateInput(
        JsonElement root,
        out UpdateEndpointInput? input,
        out string? errorMessage)
    {
        input = null;
        errorMessage = null;

        var hasUrl = false;
        string? url = null;
        if (root.TryGetProperty("url", out var urlElement))
        {
            hasUrl = true;
            if (urlElement.ValueKind == JsonValueKind.String)
            {
                url = urlElement.GetString();
            }
            else if (urlElement.ValueKind != JsonValueKind.Null)
            {
                errorMessage = "Property 'url' must be a string.";
                return false;
            }
        }

        var hasDescription = false;
        string? description = null;
        if (root.TryGetProperty("description", out var descElement))
        {
            hasDescription = true;
            if (descElement.ValueKind == JsonValueKind.String)
            {
                description = descElement.GetString();
            }
            else if (descElement.ValueKind != JsonValueKind.Null)
            {
                errorMessage = "Property 'description' must be a string or null.";
                return false;
            }
        }

        var hasEventTypes = false;
        List<string>? eventTypes = null;
        if (root.TryGetProperty("eventTypes", out var eventTypesElement))
        {
            hasEventTypes = true;
            if (eventTypesElement.ValueKind == JsonValueKind.Array)
            {
                eventTypes = [];
                foreach (var item in eventTypesElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        errorMessage = "Property 'eventTypes' must be an array of strings.";
                        return false;
                    }

                    eventTypes.Add(item.GetString()!);
                }
            }
            else if (eventTypesElement.ValueKind != JsonValueKind.Null)
            {
                errorMessage = "Property 'eventTypes' must be an array of strings.";
                return false;
            }
        }

        var hasMaxConcurrency = false;
        int? maxConcurrency = null;
        if (root.TryGetProperty("maxConcurrency", out var maxConcurrencyElement))
        {
            hasMaxConcurrency = true;
            if (maxConcurrencyElement.ValueKind == JsonValueKind.Number &&
                maxConcurrencyElement.TryGetInt32(out var parsedConcurrency))
            {
                maxConcurrency = parsedConcurrency;
            }
            else if (maxConcurrencyElement.ValueKind != JsonValueKind.Null)
            {
                errorMessage = "Property 'maxConcurrency' must be an integer.";
                return false;
            }
        }

        var hasEnabled = false;
        bool? enabled = null;
        if (root.TryGetProperty("enabled", out var enabledElement))
        {
            hasEnabled = true;
            if (enabledElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                enabled = enabledElement.GetBoolean();
            }
            else if (enabledElement.ValueKind != JsonValueKind.Null)
            {
                errorMessage = "Property 'enabled' must be a boolean.";
                return false;
            }
        }

        input = new UpdateEndpointInput(
            hasUrl,
            url,
            hasDescription,
            description,
            hasEventTypes,
            eventTypes,
            hasMaxConcurrency,
            maxConcurrency,
            hasEnabled,
            enabled);

        return true;
    }
}

