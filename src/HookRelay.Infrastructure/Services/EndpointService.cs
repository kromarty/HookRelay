using HookRelay.Core.Entities;
using HookRelay.Core.Matching;
using HookRelay.Core.Options;
using HookRelay.Core.Security;
using HookRelay.Infrastructure.Persistence;
using HookRelay.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HookRelay.Infrastructure.Services;

public sealed record CreateEndpointInput(
    string? Url,
    string? Description,
    IReadOnlyList<string>? EventTypes,
    int? MaxConcurrency,
    bool? Enabled);

public sealed record UpdateEndpointInput(
    bool HasUrl,
    string? Url,
    bool HasDescription,
    string? Description,
    bool HasEventTypes,
    IReadOnlyList<string>? EventTypes,
    bool HasMaxConcurrency,
    int? MaxConcurrency,
    bool HasEnabled,
    bool? Enabled);

public sealed record CreatedEndpointResult(WebhookEndpoint Endpoint, string Secret);

public sealed partial class EndpointService
{
    public const int MaxDescriptionLength = 500;
    public const int MaxEventTypesCount = 100;
    public const int MaxConcurrencyUpperBound = 1000;

    private readonly HookRelayDbContext _dbContext;
    private readonly EndpointUrlValidator _urlValidator;
    private readonly EndpointSecretProtector _secretProtector;
    private readonly IOptions<DeliveryOptions> _deliveryOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<EndpointService> _logger;

    public EndpointService(
        HookRelayDbContext dbContext,
        EndpointUrlValidator urlValidator,
        EndpointSecretProtector secretProtector,
        IOptions<DeliveryOptions> deliveryOptions,
        TimeProvider timeProvider,
        ILogger<EndpointService> logger)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(urlValidator);
        ArgumentNullException.ThrowIfNull(secretProtector);
        ArgumentNullException.ThrowIfNull(deliveryOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _dbContext = dbContext;
        _urlValidator = urlValidator;
        _secretProtector = secretProtector;
        _deliveryOptions = deliveryOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<(CreatedEndpointResult? Result, ValidationFailure? Validation)> CreateEndpointAsync(
        Guid tenantId,
        CreateEndpointInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        var urlValidation = await _urlValidator.ValidateAsync(input.Url, _deliveryOptions.Value, cancellationToken);
        if (!urlValidation.IsValid)
        {
            AddError(errors, "url", urlValidation.ErrorMessage!);
        }

        ValidateDescription(input.Description, errors);
        var normalizedEventTypes = ValidateAndNormalizeEventTypes(input.EventTypes, errors);

        var maxConcurrency = input.MaxConcurrency ?? WebhookEndpoint.DefaultMaxConcurrency;
        ValidateMaxConcurrency(maxConcurrency, errors);

        if (errors.Count > 0)
        {
            return (null, ToValidationFailure(errors));
        }

        var enabled = input.Enabled ?? true;
        var now = _timeProvider.GetUtcNow();
        var plaintextSecret = EndpointSecretProtector.GeneratePlaintextSecret();
        var protectedSecret = _secretProtector.Protect(plaintextSecret);

        var endpoint = new WebhookEndpoint
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            TargetUri = urlValidation.ParsedUri!,
            Description = NormalizeDescription(input.Description),
            EventTypes = normalizedEventTypes,
            SecretProtected = protectedSecret,
            Status = enabled ? EndpointStatus.Active : EndpointStatus.Disabled,
            DisabledReason = enabled ? null : "manual",
            MaxConcurrency = maxConcurrency,
            CreatedAt = now,
            UpdatedAt = now
        };

        _dbContext.Endpoints.Add(endpoint);
        await _dbContext.SaveChangesAsync(cancellationToken);

        LogEndpointCreated(_logger, endpoint.Id, tenantId, endpoint.Status);

        return (new CreatedEndpointResult(endpoint, plaintextSecret), null);
    }

    public async Task<CursorPage<WebhookEndpoint>> ListEndpointsAsync(
        Guid tenantId,
        int limit,
        Guid? cursorId,
        CancellationToken cancellationToken = default)
    {
        var query = _dbContext.Endpoints
            .AsNoTracking()
            .Where(e => e.TenantId == tenantId && e.DeletedAt == null);

        if (cursorId.HasValue)
        {
            var cursor = cursorId.Value;
            query = query.Where(e => e.Id.CompareTo(cursor) < 0);
        }

        var rows = await query
            .OrderByDescending(e => e.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            nextCursor = CursorPagination.EncodeCursor(rows[^1].Id);
        }

        return new CursorPage<WebhookEndpoint>(rows, nextCursor);
    }

    public async Task<WebhookEndpoint?> GetEndpointAsync(
        Guid tenantId,
        Guid endpointId,
        CancellationToken cancellationToken = default)
    {
        return await _dbContext.Endpoints
            .AsNoTracking()
            .FirstOrDefaultAsync(
                e => e.Id == endpointId && e.TenantId == tenantId && e.DeletedAt == null,
                cancellationToken);
    }

    public async Task<(WebhookEndpoint? Endpoint, bool NotFound, ValidationFailure? Validation)> UpdateEndpointAsync(
        Guid tenantId,
        Guid endpointId,
        UpdateEndpointInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var exists = await _dbContext.Endpoints
            .AsNoTracking()
            .AnyAsync(
                e => e.Id == endpointId && e.TenantId == tenantId && e.DeletedAt == null,
                cancellationToken);

        if (!exists)
        {
            return (null, true, null);
        }

        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        Uri? validatedUri = null;
        List<string>? normalizedEventTypes = null;

        if (input.HasUrl)
        {
            var urlValidation = await _urlValidator.ValidateAsync(input.Url, _deliveryOptions.Value, cancellationToken);
            if (!urlValidation.IsValid)
            {
                AddError(errors, "url", urlValidation.ErrorMessage!);
            }
            else
            {
                validatedUri = urlValidation.ParsedUri;
            }
        }

        if (input.HasDescription)
        {
            ValidateDescription(input.Description, errors);
        }

        if (input.HasEventTypes)
        {
            normalizedEventTypes = ValidateAndNormalizeEventTypes(input.EventTypes, errors);
        }

        if (input.HasMaxConcurrency)
        {
            if (input.MaxConcurrency is null)
            {
                AddError(errors, "maxConcurrency", "maxConcurrency cannot be null.");
            }
            else
            {
                ValidateMaxConcurrency(input.MaxConcurrency.Value, errors);
            }
        }

        if (input.HasEnabled && input.Enabled is null)
        {
            AddError(errors, "enabled", "enabled cannot be null.");
        }

        if (errors.Count > 0)
        {
            return (null, false, ToValidationFailure(errors));
        }

        var now = _timeProvider.GetUtcNow();
        var normalizedDescription = input.HasDescription ? NormalizeDescription(input.Description) : null;

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        var updatedRows = await _dbContext.Endpoints
            .Where(e => e.Id == endpointId && e.TenantId == tenantId && e.DeletedAt == null)
            .ExecuteUpdateAsync(
                setters =>
                {
                    setters.SetProperty(e => e.UpdatedAt, now);

                    if (validatedUri is not null)
                    {
                        setters.SetProperty(e => e.TargetUri, validatedUri);
                    }

                    if (input.HasDescription)
                    {
                        setters.SetProperty(e => e.Description, normalizedDescription);
                    }

                    if (normalizedEventTypes is not null)
                    {
                        setters.SetProperty(e => e.EventTypes, normalizedEventTypes);
                    }

                    if (input.HasMaxConcurrency && input.MaxConcurrency.HasValue)
                    {
                        setters.SetProperty(e => e.MaxConcurrency, input.MaxConcurrency.Value);
                    }

                    if (input.HasEnabled && input.Enabled.HasValue)
                    {
                        if (input.Enabled.Value)
                        {
                            setters.SetProperty(
                                e => e.DisabledReason,
                                e => e.Status != EndpointStatus.Active ? null : e.DisabledReason);
                            setters.SetProperty(
                                e => e.ConsecutiveFailures,
                                e => e.Status != EndpointStatus.Active ? 0 : e.ConsecutiveFailures);
                            setters.SetProperty(
                                e => e.CircuitOpenUntil,
                                e => e.Status != EndpointStatus.Active ? null : e.CircuitOpenUntil);
                            setters.SetProperty(
                                e => e.CircuitTrips,
                                e => e.Status != EndpointStatus.Active ? 0 : e.CircuitTrips);
                            setters.SetProperty(
                                e => e.ProbeLockedUntil,
                                e => e.Status != EndpointStatus.Active ? null : e.ProbeLockedUntil);
                            setters.SetProperty(e => e.Status, EndpointStatus.Active);
                        }
                        else
                        {
                            setters.SetProperty(e => e.Status, EndpointStatus.Disabled);
                            setters.SetProperty(e => e.DisabledReason, "manual");
                        }
                    }
                },
                cancellationToken);

        if (updatedRows == 0)
        {
            return (null, true, null);
        }

        var updatedEndpoint = await _dbContext.Endpoints
            .AsNoTracking()
            .FirstAsync(e => e.Id == endpointId && e.TenantId == tenantId, cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        LogEndpointUpdated(_logger, updatedEndpoint.Id, tenantId, updatedEndpoint.Status);

        return (updatedEndpoint, false, null);
    }

    public async Task<bool> DeleteEndpointAsync(
        Guid tenantId,
        Guid endpointId,
        CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        var deletedRows = await _dbContext.Endpoints
            .Where(e => e.Id == endpointId && e.TenantId == tenantId && e.DeletedAt == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(e => e.DeletedAt, now)
                    .SetProperty(e => e.Status, EndpointStatus.Disabled)
                    .SetProperty(e => e.DisabledReason, "deleted")
                    .SetProperty(e => e.UpdatedAt, now),
                cancellationToken);

        if (deletedRows == 0)
        {
            return false;
        }

        await _dbContext.Deliveries
            .Where(d => d.TenantId == tenantId
                && d.EndpointId == endpointId
                && (d.Status == DeliveryStatus.Pending || d.Status == DeliveryStatus.InFlight))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(d => d.Status, DeliveryStatus.Failed)
                    .SetProperty(d => d.LastError, "endpoint_deleted")
                    .SetProperty(d => d.CompletedAt, now)
                    .SetProperty(d => d.NextAttemptAt, (DateTimeOffset?)null)
                    .SetProperty(d => d.LockedBy, (string?)null)
                    .SetProperty(d => d.LockedUntil, (DateTimeOffset?)null),
                cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        LogEndpointDeleted(_logger, endpointId, tenantId);

        return true;
    }

    private static void ValidateDescription(string? description, Dictionary<string, List<string>> errors)
    {
        if (description is not null && description.Length > MaxDescriptionLength)
        {
            AddError(errors, "description", $"Description must not exceed {MaxDescriptionLength} characters.");
        }
    }

    private static string? NormalizeDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        return description.Trim();
    }

    private static List<string> ValidateAndNormalizeEventTypes(
        IReadOnlyList<string>? eventTypes,
        Dictionary<string, List<string>> errors)
    {
        if (eventTypes is null || eventTypes.Count == 0)
        {
            AddError(errors, "eventTypes", "At least one event type subscription is required.");
            return [];
        }

        if (eventTypes.Count > MaxEventTypesCount)
        {
            AddError(errors, "eventTypes", $"Event types count must not exceed {MaxEventTypesCount}.");
            return [];
        }

        var normalized = new List<string>(eventTypes.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < eventTypes.Count; i++)
        {
            var pattern = eventTypes[i];
            if (!EventTypeMatcher.IsValidSubscriptionPattern(pattern))
            {
                AddError(errors, "eventTypes", $"Invalid event type pattern at index {i}.");
                continue;
            }

            if (seen.Add(pattern))
            {
                normalized.Add(pattern);
            }
        }

        return normalized;
    }

    private static void ValidateMaxConcurrency(int maxConcurrency, Dictionary<string, List<string>> errors)
    {
        if (maxConcurrency is < 1 or > MaxConcurrencyUpperBound)
        {
            AddError(
                errors,
                "maxConcurrency",
                $"maxConcurrency must be between 1 and {MaxConcurrencyUpperBound}.");
        }
    }

    private static void AddError(Dictionary<string, List<string>> errors, string field, string message)
    {
        if (!errors.TryGetValue(field, out var list))
        {
            list = [];
            errors[field] = list;
        }

        list.Add(message);
    }

    private static ValidationFailure ToValidationFailure(Dictionary<string, List<string>> errors)
    {
        var dict = new Dictionary<string, string[]>(errors.Count, StringComparer.Ordinal);
        foreach (var (field, messages) in errors)
        {
            dict[field] = [.. messages];
        }

        return new ValidationFailure(dict);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Created endpoint {EndpointId} for tenant {TenantId} with status {Status}")]
    private static partial void LogEndpointCreated(
        ILogger logger,
        Guid endpointId,
        Guid tenantId,
        EndpointStatus status);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Updated endpoint {EndpointId} for tenant {TenantId} (status {Status})")]
    private static partial void LogEndpointUpdated(
        ILogger logger,
        Guid endpointId,
        Guid tenantId,
        EndpointStatus status);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Deleted endpoint {EndpointId} for tenant {TenantId}")]
    private static partial void LogEndpointDeleted(
        ILogger logger,
        Guid endpointId,
        Guid tenantId);
}
