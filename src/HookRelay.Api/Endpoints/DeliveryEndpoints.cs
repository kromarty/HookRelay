using System.Security.Claims;
using HookRelay.Api.Auth;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Services;

namespace HookRelay.Api.Endpoints;

internal static class DeliveryEndpoints
{
    public static IEndpointRouteBuilder MapDeliveryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/v1/deliveries")
            .RequireAuthorization()
            .WithTags("Deliveries");

        group.MapGet("/", ListDeliveriesAsync)
            .Produces<PagedResponse<DeliverySummaryResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/{id:guid}", GetDeliveryAsync)
            .Produces<DeliveryDetailsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/replay", ReplayDeliveryAsync)
            .Produces<ReplayDeliveryResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    private static async Task<IResult> ListDeliveriesAsync(
        int? limit,
        string? cursor,
        Guid? endpointId,
        Guid? eventId,
        string? status,
        DateTimeOffset? from,
        DateTimeOffset? to,
        ClaimsPrincipal user,
        DeliveryQueryService deliveryQueryService,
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

        DeliveryStatus? parsedStatus = null;
        if (status is not null)
        {
            if (!DeliveryContractMappings.TryParseStatus(status, out var statusValue))
            {
                return ProblemResults.BadRequest(
                    "Query parameter 'status' must be one of: pending, in_flight, succeeded, failed.");
            }

            parsedStatus = statusValue;
        }

        if (from.HasValue && to.HasValue && from.Value > to.Value)
        {
            return ProblemResults.BadRequest("Query parameter 'from' must not be greater than 'to'.");
        }

        var tenantId = user.GetTenantId();
        var page = await deliveryQueryService.ListDeliveriesAsync(
            tenantId,
            new DeliveryListFilter(endpointId, eventId, parsedStatus, from, to),
            effectiveLimit,
            cursorId,
            cancellationToken);

        var items = page.Items
            .Select(DeliveryContractMappings.ToSummaryResponse)
            .ToList();

        return Results.Ok(new PagedResponse<DeliverySummaryResponse>(items, page.NextCursor));
    }

    private static async Task<IResult> GetDeliveryAsync(
        Guid id,
        ClaimsPrincipal user,
        DeliveryQueryService deliveryQueryService,
        CancellationToken cancellationToken)
    {
        var tenantId = user.GetTenantId();
        var item = await deliveryQueryService.GetDeliveryAsync(tenantId, id, cancellationToken);
        if (item is null)
        {
            return ProblemResults.NotFound("Delivery was not found.");
        }

        return Results.Ok(DeliveryContractMappings.ToDetailsResponse(item));
    }

    private static async Task<IResult> ReplayDeliveryAsync(
        Guid id,
        ClaimsPrincipal user,
        DeliveryReplayService replayService,
        CancellationToken cancellationToken)
    {
        var tenantId = user.GetTenantId();
        var result = await replayService.ReplayDeliveryAsync(tenantId, id, cancellationToken);

        return result.Status switch
        {
            ReplayOutcomeStatus.NotFound => ProblemResults.NotFound("Delivery or endpoint was not found."),
            ReplayOutcomeStatus.EndpointDisabled => ProblemResults.Forbidden("Endpoint is disabled."),
            ReplayOutcomeStatus.DeliveryNotCompleted => ProblemResults.Conflict("Only completed deliveries can be replayed."),
            ReplayOutcomeStatus.Succeeded => Results.Accepted(
                $"/v1/deliveries/{result.DeliveryId}",
                new ReplayDeliveryResponse(result.DeliveryId!.Value, result.ReplayOf!.Value)),
            _ => throw new InvalidOperationException($"Unexpected replay outcome: {result.Status}.")
        };
    }
}

