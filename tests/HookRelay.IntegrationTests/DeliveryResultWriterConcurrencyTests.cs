using System.Net.Http.Json;
using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class DeliveryResultWriterConcurrencyTests : IAsyncLifetime
{
    private const string WorkerId = "writer-test-worker";
    private static readonly TimeSpan _completionTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] _eventTypes = ["order.*"];

    private readonly PostgresContainerFixture _fixture;

    public DeliveryResultWriterConcurrencyTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => _fixture.Factory.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task WriteResultAsync_SuccessOnPristineEndpoint_DoesNotWaitForEndpointRowLock()
    {
        var claimed = (await SeedAndClaimAsync(1)).ShouldHaveSingleItem();

        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, "SELECT 1 FROM endpoints WHERE id = @id FOR NO KEY UPDATE;", claimed.EndpointId);

        (await WriteAsync(claimed, Success()).WaitAsync(_completionTimeout)).ShouldBe(DeliveryWriteStatus.Recorded);
        await transaction.RollbackAsync();

        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
        var delivery = await db.Deliveries.AsNoTracking().SingleAsync();
        delivery.Status.ShouldBe(DeliveryStatus.Succeeded);
        delivery.CompletedAt.ShouldNotBeNull();
        delivery.NextAttemptAt.ShouldBeNull();
        delivery.LockedBy.ShouldBeNull();
        delivery.LockedUntil.ShouldBeNull();
        delivery.LastStatusCode.ShouldBe(200);
        delivery.LastError.ShouldBeNull();

        var attempt = await db.DeliveryAttempts.AsNoTracking().SingleAsync();
        attempt.DeliveryId.ShouldBe(claimed.DeliveryId);
        attempt.AttemptNo.ShouldBe(1);
        attempt.DurationMs.ShouldBe(12);
        attempt.StatusCode.ShouldBe(200);
        attempt.Error.ShouldBeNull();
        attempt.ResponseSnippet.ShouldBe("ok");
    }

    [Fact]
    public async Task WriteResultAsync_FailureWhileIngestHoldsKeyShare_DoesNotWait()
    {
        var claimed = (await SeedAndClaimAsync(1)).ShouldHaveSingleItem();

        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, "SELECT 1 FROM endpoints WHERE id = @id FOR KEY SHARE;", claimed.EndpointId);

        (await WriteAsync(claimed, Failure()).WaitAsync(_completionTimeout)).ShouldBe(DeliveryWriteStatus.Recorded);
        (await GetEndpointAsync()).ConsecutiveFailures.ShouldBe(1);
    }

    [Fact]
    public async Task WriteResultAsync_SuccessAfterCommittedFailure_ResetsFailureCounter()
    {
        var claimed = await SeedAndClaimAsync(2);

        (await WriteAsync(claimed[0], Failure())).ShouldBe(DeliveryWriteStatus.Recorded);
        (await GetEndpointAsync()).ConsecutiveFailures.ShouldBe(1);

        (await WriteAsync(claimed[1], Success())).ShouldBe(DeliveryWriteStatus.Recorded);
        (await GetEndpointAsync()).ConsecutiveFailures.ShouldBe(0);
    }

    [Fact]
    public async Task WriteResultAsync_SuccessDuringUncommittedFailure_IsOrderedBeforeFailure()
    {
        var claimed = (await SeedAndClaimAsync(1)).ShouldHaveSingleItem();

        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(
            connection,
            "UPDATE endpoints SET consecutive_failures = consecutive_failures + 1 WHERE id = @id;",
            claimed.EndpointId);

        (await WriteAsync(claimed, Success()).WaitAsync(_completionTimeout)).ShouldBe(DeliveryWriteStatus.Recorded);
        await transaction.CommitAsync();

        // The success serializes before the failure, so it must not erase the failure counted after it.
        (await GetEndpointAsync()).ConsecutiveFailures.ShouldBe(1);
    }

    [Theory]
    [InlineData("status = 'circuit_open', circuit_trips = 1, circuit_open_until = now() + interval '5 minutes', consecutive_failures = 10")]
    [InlineData("status = 'disabled', disabled_reason = 'manual'")]
    public async Task WriteResultAsync_LateSuccessOnInactiveEndpoint_RecordsWithoutChangingEndpoint(string endpointState)
    {
        var claimed = (await SeedAndClaimAsync(1)).ShouldHaveSingleItem();
        await using (var connection = await OpenConnectionAsync())
        {
            await ExecuteAsync(connection, $"UPDATE endpoints SET {endpointState} WHERE id = @id;", claimed.EndpointId);
        }

        var before = await GetEndpointAsync();
        (await WriteAsync(claimed, Success())).ShouldBe(DeliveryWriteStatus.Recorded);
        var after = await GetEndpointAsync();

        after.Status.ShouldBe(before.Status);
        after.ConsecutiveFailures.ShouldBe(before.ConsecutiveFailures);
        after.CircuitTrips.ShouldBe(before.CircuitTrips);
        after.CircuitOpenUntil.ShouldBe(before.CircuitOpenUntil);
        after.DisabledReason.ShouldBe(before.DisabledReason);
    }

    [Fact]
    public async Task WriteResultAsync_SuccessBlockedByUncommittedDelete_ReturnsLeaseLostWithoutAttempt()
    {
        var claimed = (await SeedAndClaimAsync(1)).ShouldHaveSingleItem();

        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // Mirrors EndpointService.DeleteEndpointAsync: endpoint first, then its unfinished deliveries.
        await ExecuteAsync(
            connection,
            "UPDATE endpoints SET deleted_at = now(), status = 'disabled', disabled_reason = 'deleted' WHERE id = @id;",
            claimed.EndpointId);
        await ExecuteAsync(
            connection,
            """
            UPDATE deliveries
            SET status = 'failed', last_error = 'endpoint_deleted', completed_at = now(),
                next_attempt_at = NULL, locked_by = NULL, locked_until = NULL
            WHERE endpoint_id = @id;
            """,
            claimed.EndpointId);

        var writeTask = WriteAsync(claimed, Success());
        await WaitForBlockedWriterAsync();
        writeTask.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync();

        (await writeTask.WaitAsync(_completionTimeout)).ShouldBe(DeliveryWriteStatus.LeaseLost);

        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
        (await db.Deliveries.AsNoTracking().SingleAsync()).LastError.ShouldBe("endpoint_deleted");
        (await db.DeliveryAttempts.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task WriteResultAsync_SameSuccessWrittenConcurrently_RecordsExactlyOneAttempt()
    {
        var claimed = (await SeedAndClaimAsync(1)).ShouldHaveSingleItem();

        var statuses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => WriteAsync(claimed, Success())))
            .WaitAsync(_completionTimeout);

        statuses.Count(s => s == DeliveryWriteStatus.Recorded).ShouldBe(1);
        statuses.Count(s => s == DeliveryWriteStatus.LeaseLost).ShouldBe(7);

        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
        (await db.DeliveryAttempts.CountAsync()).ShouldBe(1);
    }

    private static DeliveryAttemptResult Success() =>
        new(DeliveryOutcomeKind.Success, DateTimeOffset.UtcNow, 12, 200, null, "ok");

    private static DeliveryAttemptResult Failure() =>
        new(DeliveryOutcomeKind.HttpError, DateTimeOffset.UtcNow, 12, 500, null, "error");

    private async Task<IReadOnlyList<ClaimedDelivery>> SeedAndClaimAsync(int count)
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Result Writer Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var endpointResponse = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new { url = "https://example.com/hooks/writer", eventTypes = _eventTypes });
        endpointResponse.EnsureSuccessStatusCode();

        for (var i = 0; i < count; i++)
        {
            using var eventResponse = await client.PostAsJsonAsync(
                "/v1/events",
                new { eventType = "order.created", payload = new { seq = i } });
            eventResponse.EnsureSuccessStatusCode();
        }

        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var claimed = await scope.ServiceProvider.GetRequiredService<DeliveryClaimer>().ClaimBatchAsync(WorkerId, count);
        claimed.Count.ShouldBe(count);
        return claimed;
    }

    private async Task<DeliveryWriteStatus> WriteAsync(ClaimedDelivery delivery, DeliveryAttemptResult result)
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DeliveryResultWriter>()
            .WriteResultAsync(delivery, WorkerId, result);
    }

    private async Task<WebhookEndpoint> GetEndpointAsync()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<HookRelayDbContext>()
            .Endpoints.AsNoTracking().SingleAsync();
    }

    private async Task WaitForBlockedWriterAsync()
    {
        await using var connection = await OpenConnectionAsync();
        using var timeout = new CancellationTokenSource(_completionTimeout);
        while (true)
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1 FROM pg_stat_activity
                    WHERE datname = current_database()
                      AND wait_event_type = 'Lock'
                      AND query LIKE '%INSERT INTO delivery_attempts%');
                """,
                connection);
            if ((bool)(await command.ExecuteScalarAsync(timeout.Token))!)
            {
                return;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync()
    {
        var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, Guid endpointId)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", endpointId);
        await command.ExecuteNonQueryAsync();
    }
}
