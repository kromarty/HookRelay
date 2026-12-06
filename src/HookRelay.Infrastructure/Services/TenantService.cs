using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Persistence;
using HookRelay.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace HookRelay.Infrastructure.Services;

public sealed record CreatedTenantResult(Tenant Tenant, ApiKey ApiKey, string ApiKeySecret);

public sealed partial class TenantService
{
    public const int MaxTenantNameLength = 200;

    private readonly HookRelayDbContext _dbContext;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TenantService> _logger;

    public TenantService(
        HookRelayDbContext dbContext,
        TimeProvider timeProvider,
        ILogger<TenantService> logger)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _dbContext = dbContext;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<(CreatedTenantResult? Result, ValidationFailure? Validation)> CreateTenantAsync(
        string? name,
        CancellationToken cancellationToken = default)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return (null, ValidationFailure.ForField("name", "Tenant name is required."));
        }

        if (trimmed.Length > MaxTenantNameLength)
        {
            return (null, ValidationFailure.ForField("name", $"Tenant name must not exceed {MaxTenantNameLength} characters."));
        }

        var now = _timeProvider.GetUtcNow();
        var generatedKey = ApiKeyGenerator.Generate();

        var tenant = new Tenant
        {
            Id = Guid.CreateVersion7(),
            Name = trimmed,
            CreatedAt = now
        };

        var apiKey = new ApiKey
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Name = "default",
            KeyPrefix = generatedKey.Prefix,
            KeyHash = generatedKey.Hash,
            CreatedAt = now
        };

        _dbContext.Tenants.Add(tenant);
        _dbContext.ApiKeys.Add(apiKey);
        await _dbContext.SaveChangesAsync(cancellationToken);

        LogTenantCreated(_logger, tenant.Id, apiKey.Id, apiKey.KeyPrefix);

        return (new CreatedTenantResult(tenant, apiKey, generatedKey.Secret), null);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Created tenant {TenantId} with initial API key {ApiKeyId} (prefix {KeyPrefix})")]
    private static partial void LogTenantCreated(
        ILogger logger,
        Guid tenantId,
        Guid apiKeyId,
        string keyPrefix);
}
