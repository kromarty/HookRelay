using System.Security.Claims;
using System.Text.Json;
using HookRelay.Api.Auth;
using HookRelay.Api.Contracts;
using HookRelay.Infrastructure.Services;

namespace HookRelay.Api.Endpoints;

internal static class EndpointEndpoints
{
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

