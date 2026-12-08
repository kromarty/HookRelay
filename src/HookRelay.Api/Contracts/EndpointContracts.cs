using System.Diagnostics.CodeAnalysis;
using HookRelay.Core.Entities;

namespace HookRelay.Api.Contracts;

[SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "JSON wire contract binds raw URL string so custom 422 validation runs.")]
public sealed record CreateEndpointRequest(
    string? Url,
    string? Description,
    IReadOnlyList<string>? EventTypes,
    int? MaxConcurrency,
    bool? Enabled);

[SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "JSON wire contract documents raw URL string for OpenAPI.")]
public sealed record UpdateEndpointRequest(
    string? Url,
    string? Description,
    IReadOnlyList<string>? EventTypes,
    int? MaxConcurrency,
    bool? Enabled);

[SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "JSON wire contract matches docs/API.md.")]
public sealed record CreateEndpointResponse(
    Guid Id,
    string Url,
    string? Description,
    IReadOnlyList<string> EventTypes,
    string Status,
    int MaxConcurrency,
    DateTimeOffset CreatedAt,
    string Secret);

[SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "JSON wire contract matches docs/API.md.")]
public sealed record EndpointSummaryResponse(
    Guid Id,
    string Url,
    string? Description,
    IReadOnlyList<string> EventTypes,
    string Status,
    int MaxConcurrency,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

[SuppressMessage("Design", "CA1056:URI-like properties should not be strings", Justification = "JSON wire contract matches docs/API.md.")]
public sealed record EndpointDetailsResponse(
    Guid Id,
    string Url,
    string? Description,
    IReadOnlyList<string> EventTypes,
    string Status,
    int MaxConcurrency,
    int ConsecutiveFailures,
    DateTimeOffset? CircuitOpenUntil,
    string? DisabledReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record RotateEndpointSecretResponse(
    string Secret,
    DateTimeOffset PreviousSecretExpiresAt);

public sealed record SendTestEventResponse(
    Guid EventId,
    Guid DeliveryId);

public sealed record ReplayFailedRequest(
    DateTimeOffset? From,
    DateTimeOffset? To);

public sealed record ReplayFailedResponse(
    int Replayed);

internal static class EndpointContractMappings
{
    public static string FormatStatus(EndpointStatus status) => status switch
    {
        EndpointStatus.Active => "active",
        EndpointStatus.CircuitOpen => "circuit_open",
        EndpointStatus.Disabled => "disabled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported endpoint status.")
    };

    public static CreateEndpointResponse ToCreateResponse(WebhookEndpoint endpoint, string secret) =>
        new(
            endpoint.Id,
            endpoint.Url,
            endpoint.Description,
            endpoint.EventTypes,
            FormatStatus(endpoint.Status),
            endpoint.MaxConcurrency,
            endpoint.CreatedAt.ToUniversalTime(),
            secret);

    public static EndpointSummaryResponse ToSummaryResponse(WebhookEndpoint endpoint) =>
        new(
            endpoint.Id,
            endpoint.Url,
            endpoint.Description,
            endpoint.EventTypes,
            FormatStatus(endpoint.Status),
            endpoint.MaxConcurrency,
            endpoint.CreatedAt.ToUniversalTime(),
            endpoint.UpdatedAt.ToUniversalTime());

    public static EndpointDetailsResponse ToDetailsResponse(WebhookEndpoint endpoint) =>
        new(
            endpoint.Id,
            endpoint.Url,
            endpoint.Description,
            endpoint.EventTypes,
            FormatStatus(endpoint.Status),
            endpoint.MaxConcurrency,
            endpoint.ConsecutiveFailures,
            endpoint.CircuitOpenUntil?.ToUniversalTime(),
            endpoint.DisabledReason,
            endpoint.CreatedAt.ToUniversalTime(),
            endpoint.UpdatedAt.ToUniversalTime());
}

