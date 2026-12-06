using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Persistence;
using HookRelay.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HookRelay.Infrastructure.Services;

public sealed record CreatedApiKeyResult(ApiKey ApiKey, string Secret);

public sealed record AuthenticatedApiKey(Guid ApiKeyId, Guid TenantId, string KeyPrefix);

public enum RevokeApiKeyStatus
{
    Revoked,
    NotFound,
    CannotRevokeLastActiveKey
}

public sealed partial class ApiKeyService
{
    public const int MaxKeyNameLength = 200;
    private static readonly TimeSpan _lastUsedUpdateInterval = TimeSpan.FromMinutes(1);
    private const string DummyHexHash = "0000000000000000000000000000000000000000000000000000000000000000";

    private readonly HookRelayDbContext _dbContext;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ApiKeyService> _logger;

    public ApiKeyService(
        HookRelayDbContext dbContext,
        TimeProvider timeProvider,
        ILogger<ApiKeyService> logger)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _dbContext = dbContext;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<AuthenticatedApiKey?> AuthenticateAsync(
        string? bearerToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(bearerToken) ||
            bearerToken.Length > 256 ||
            !bearerToken.StartsWith(ApiKeyGenerator.KeyHeaderPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var candidateHash = ApiKeyGenerator.ComputeSha256Hex(bearerToken);

        var apiKey = await _dbContext.ApiKeys
            .AsNoTracking()
            .FirstOrDefaultAsync(k => k.KeyHash == candidateHash, cancellationToken);

        if (apiKey is null)
        {
            _ = ApiKeyGenerator.VerifyHashFixedTime(DummyHexHash, candidateHash);
            return null;
        }

        if (!ApiKeyGenerator.VerifyHashFixedTime(apiKey.KeyHash, candidateHash) || apiKey.RevokedAt is not null)
        {
            return null;
        }

        var now = _timeProvider.GetUtcNow();
        if (apiKey.LastUsedAt is null || (now - apiKey.LastUsedAt.Value) >= _lastUsedUpdateInterval)
        {
            var threshold = now - _lastUsedUpdateInterval;
            await _dbContext.ApiKeys
                .Where(k => k.Id == apiKey.Id && (k.LastUsedAt == null || k.LastUsedAt <= threshold))
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(k => k.LastUsedAt, now),
                    cancellationToken);
        }

        return new AuthenticatedApiKey(apiKey.Id, apiKey.TenantId, apiKey.KeyPrefix);
    }

    public async Task<(CreatedApiKeyResult? Result, ValidationFailure? Validation)> CreateApiKeyAsync(
        Guid tenantId,
        string? name,
        CancellationToken cancellationToken = default)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return (null, ValidationFailure.ForField("name", "API key name is required."));
        }

        if (trimmed.Length > MaxKeyNameLength)
        {
            return (null, ValidationFailure.ForField("name", $"API key name must not exceed {MaxKeyNameLength} characters."));
        }

        var now = _timeProvider.GetUtcNow();
        var generated = ApiKeyGenerator.Generate();

        var apiKey = new ApiKey
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = trimmed,
            KeyPrefix = generated.Prefix,
            KeyHash = generated.Hash,
            CreatedAt = now
        };

        _dbContext.ApiKeys.Add(apiKey);
        await _dbContext.SaveChangesAsync(cancellationToken);

        LogApiKeyCreated(_logger, apiKey.Id, apiKey.KeyPrefix, tenantId);

        return (new CreatedApiKeyResult(apiKey, generated.Secret), null);
    }

    public async Task<CursorPage<ApiKey>> ListActiveApiKeysAsync(
        Guid tenantId,
        int limit,
        Guid? cursorId,
        CancellationToken cancellationToken = default)
    {
        var query = _dbContext.ApiKeys
            .AsNoTracking()
            .Where(k => k.TenantId == tenantId && k.RevokedAt == null);

        if (cursorId.HasValue)
        {
            var cursor = cursorId.Value;
            query = query.Where(k => k.Id.CompareTo(cursor) < 0);
        }

        var rows = await query
            .OrderByDescending(k => k.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            nextCursor = CursorPagination.EncodeCursor(rows[^1].Id);
        }

        return new CursorPage<ApiKey>(rows, nextCursor);
    }

    public async Task<RevokeApiKeyStatus> RevokeApiKeyAsync(
        Guid tenantId,
        Guid targetKeyId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Lock the tenant row to serialize concurrent revocations regardless of READ COMMITTED last_used_at updates.
        await _dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM tenants WHERE id = {tenantId} FOR UPDATE",
            cancellationToken);

        var activeKeys = await _dbContext.ApiKeys
            .AsNoTracking()
            .Where(k => k.TenantId == tenantId && k.RevokedAt == null)
            .Select(k => new { k.Id, k.KeyPrefix })
            .ToListAsync(cancellationToken);

        var targetKey = activeKeys.FirstOrDefault(k => k.Id == targetKeyId);
        if (targetKey is null)
        {
            return RevokeApiKeyStatus.NotFound;
        }

        if (activeKeys.Count <= 1)
        {
            return RevokeApiKeyStatus.CannotRevokeLastActiveKey;
        }

        var now = _timeProvider.GetUtcNow();
        var updatedRows = await _dbContext.ApiKeys
            .Where(k => k.Id == targetKeyId && k.TenantId == tenantId && k.RevokedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(k => k.RevokedAt, now),
                cancellationToken);

        if (updatedRows == 0)
        {
            return RevokeApiKeyStatus.NotFound;
        }

        await transaction.CommitAsync(cancellationToken);

        LogApiKeyRevoked(_logger, targetKey.Id, targetKey.KeyPrefix, tenantId);

        return RevokeApiKeyStatus.Revoked;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Created API key {ApiKeyId} (prefix {KeyPrefix}) for tenant {TenantId}")]
    private static partial void LogApiKeyCreated(
        ILogger logger,
        Guid apiKeyId,
        string keyPrefix,
        Guid tenantId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Revoked API key {ApiKeyId} (prefix {KeyPrefix}) for tenant {TenantId}")]
    private static partial void LogApiKeyRevoked(
        ILogger logger,
        Guid apiKeyId,
        string keyPrefix,
        Guid tenantId);
}
