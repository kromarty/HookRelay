using System.Data;
using HookRelay.Core.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace HookRelay.Infrastructure.Persistence;

public sealed record RetentionCleanupResult(int DeletedDeliveries, int DeletedEvents);

public sealed partial class RetentionCleanupService
{
    private const long AdvisoryLockKey = 0x4852_5245_5445_4E54; // "HRRETENT"

    public const string DeleteDeliveriesBatchSql = """
        WITH target AS (
            SELECT d.id
            FROM deliveries d
            WHERE d.status IN ('succeeded', 'failed')
              AND d.created_at < @cutoff
            ORDER BY d.created_at, d.id
            LIMIT @batch_size
            FOR UPDATE OF d SKIP LOCKED
        )
        DELETE FROM deliveries d
        USING target t
        WHERE d.id = t.id;
        """;

    public const string DeleteEventsBatchSql = """
        WITH target AS (
            SELECT e.id
            FROM events e
            WHERE e.created_at < @cutoff
              AND NOT EXISTS (
                  SELECT 1
                  FROM deliveries d
                  WHERE d.event_id = e.id
              )
            ORDER BY e.created_at, e.id
            LIMIT @batch_size
            FOR UPDATE OF e SKIP LOCKED
        )
        DELETE FROM events e
        USING target t
        WHERE e.id = t.id;
        """;

    private readonly HookRelayDbContext _dbContext;
    private readonly IOptions<RetentionOptions> _retentionOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RetentionCleanupService> _logger;

    public RetentionCleanupService(
        HookRelayDbContext dbContext,
        IOptions<RetentionOptions> retentionOptions,
        TimeProvider timeProvider,
        ILogger<RetentionCleanupService> logger)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(retentionOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _dbContext = dbContext;
        _retentionOptions = retentionOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<RetentionCleanupResult> CleanupAsync(CancellationToken cancellationToken = default)
    {
        var options = _retentionOptions.Value;
        var cutoff = _timeProvider.GetUtcNow().AddDays(-options.Days);
        var batchSize = options.BatchSize;

        await _dbContext.Database.OpenConnectionAsync(cancellationToken);
        var connection = (NpgsqlConnection)_dbContext.Database.GetDbConnection();

        if (!await TryAcquireAdvisoryLockAsync(connection, cancellationToken))
        {
            LogRetentionSkippedLocked(_logger);
            return new RetentionCleanupResult(0, 0);
        }

        try
        {
            var totalDeletedDeliveries = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                var deleted = await ExecuteDeleteBatchAsync(
                    connection,
                    DeleteDeliveriesBatchSql,
                    cutoff,
                    batchSize,
                    cancellationToken);
                totalDeletedDeliveries += deleted;
                if (deleted < batchSize)
                {
                    break;
                }
            }

            var totalDeletedEvents = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                var deleted = await ExecuteDeleteBatchAsync(
                    connection,
                    DeleteEventsBatchSql,
                    cutoff,
                    batchSize,
                    cancellationToken);
                totalDeletedEvents += deleted;
                if (deleted < batchSize)
                {
                    break;
                }
            }

            if (totalDeletedDeliveries > 0 || totalDeletedEvents > 0)
            {
                LogRetentionCompleted(_logger, totalDeletedDeliveries, totalDeletedEvents, cutoff);
            }

            return new RetentionCleanupResult(totalDeletedDeliveries, totalDeletedEvents);
        }
        finally
        {
            await ReleaseAdvisoryLockAsync(connection);
        }
    }

    private static async Task<bool> TryAcquireAdvisoryLockAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@lock_key);", connection);
        command.Parameters.Add(new NpgsqlParameter("lock_key", NpgsqlDbType.Bigint) { Value = AdvisoryLockKey });
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is true;
    }

    private async Task ReleaseAdvisoryLockAsync(NpgsqlConnection connection)
    {
        if (connection.State != ConnectionState.Open)
        {
            return;
        }

        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@lock_key);", connection);
            command.Parameters.Add(new NpgsqlParameter("lock_key", NpgsqlDbType.Bigint) { Value = AdvisoryLockKey });
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogAdvisoryUnlockFailed(_logger, ex);
        }
    }

    private static async Task<int> ExecuteDeleteBatchAsync(
        NpgsqlConnection connection,
        string sql,
        DateTimeOffset cutoff,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter("cutoff", NpgsqlDbType.TimestampTz) { Value = cutoff.ToUniversalTime() });
        command.Parameters.Add(new NpgsqlParameter("batch_size", NpgsqlDbType.Integer) { Value = batchSize });
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Retention cleanup skipped because another worker holds the advisory lock")]
    private static partial void LogRetentionSkippedLocked(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to release retention advisory lock")]
    private static partial void LogAdvisoryUnlockFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Retention cleanup deleted {DeletedDeliveries} deliveries and {DeletedEvents} events older than {Cutoff}")]
    private static partial void LogRetentionCompleted(
        ILogger logger,
        int deletedDeliveries,
        int deletedEvents,
        DateTimeOffset cutoff);
}

