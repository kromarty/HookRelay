using System.Security.Claims;
using HookRelay.Api.Auth;
using HookRelay.Api.Contracts;
using HookRelay.Infrastructure.Services;

namespace HookRelay.Api.Endpoints;

internal static class ApiKeyEndpoints
{
    public static IEndpointRouteBuilder MapApiKeyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/api-keys")
            .RequireAuthorization()
            .WithTags("ApiKeys");

        group.MapPost("/", CreateApiKeyAsync)
            .Produces<CreateApiKeyResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapGet("/", ListApiKeysAsync)
            .Produces<PagedResponse<ApiKeyItemResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapDelete("/{id:guid}", RevokeApiKeyAsync)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    private static async Task<IResult> CreateApiKeyAsync(
        CreateApiKeyRequest? request,
        ClaimsPrincipal user,
        ApiKeyService apiKeyService,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return ProblemResults.BadRequest("Request body is required.");
        }

        var tenantId = user.GetTenantId();
        var (result, validation) = await apiKeyService.CreateApiKeyAsync(tenantId, request.Name, cancellationToken);
        if (validation is not null)
        {
            return ProblemResults.ValidationError(validation.Errors);
        }

        var response = new CreateApiKeyResponse(
            result!.ApiKey.Id,
            result.ApiKey.Name,
            result.ApiKey.KeyPrefix,
            result.ApiKey.CreatedAt.ToUniversalTime(),
            result.Secret);

        return Results.Created($"/v1/api-keys/{result.ApiKey.Id}", response);
    }

    private static async Task<IResult> ListApiKeysAsync(
        int? limit,
        string? cursor,
        ClaimsPrincipal user,
        ApiKeyService apiKeyService,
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
        var page = await apiKeyService.ListActiveApiKeysAsync(tenantId, effectiveLimit, cursorId, cancellationToken);

        var items = page.Items
            .Select(k => new ApiKeyItemResponse(
                k.Id,
                k.Name,
                k.KeyPrefix,
                k.CreatedAt.ToUniversalTime(),
                k.LastUsedAt?.ToUniversalTime()))
            .ToList();

        return Results.Ok(new PagedResponse<ApiKeyItemResponse>(items, page.NextCursor));
    }

    private static async Task<IResult> RevokeApiKeyAsync(
        Guid id,
        ClaimsPrincipal user,
        ApiKeyService apiKeyService,
        CancellationToken cancellationToken)
    {
        var tenantId = user.GetTenantId();

        var status = await apiKeyService.RevokeApiKeyAsync(tenantId, id, cancellationToken);
        return status switch
        {
            RevokeApiKeyStatus.Revoked => Results.NoContent(),
            RevokeApiKeyStatus.NotFound => ProblemResults.NotFound("API key was not found."),
            RevokeApiKeyStatus.CannotRevokeLastActiveKey => ProblemResults.Conflict(
                "Cannot revoke the last active API key of the tenant."),
            _ => throw new InvalidOperationException("Unexpected revoke status.")
        };
    }
}

