using System.Data.Common;
using HookRelay.Core.Entities;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Persistence;
using HookRelay.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NpgsqlTypes;
using Serilog;
using Serilog.Events;
using Shouldly;
using Xunit.Abstractions;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class RetentionCleanupTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private readonly ITestOutputHelper _output;

    public RetentionCleanupTests(PostgresContainerFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    public Task InitializeAsync()
    {
        _fixture.Factory.LogSink.Clear();
        return _fixture.Factory.ResetDatabaseAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task CleanupAsync_DeletesOldCompletedDeliveriesAndOrphanedEventsInBatches_PreservesFreshAndReplayedData()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var oldTime = start.AddDays(-35);
        var freshTime = start.AddDays(-5);

        Guid oldEvent1Id = Guid.CreateVersion7(oldTime);
        Guid oldEvent2Id = Guid.CreateVersion7(oldTime.AddMinutes(1));
        Guid oldEvent3Id = Guid.CreateVersion7(oldTime.AddMinutes(2));
        Guid oldEventWithFreshReplayId = Guid.CreateVersion7(oldTime.AddMinutes(3));
        Guid freshEventId = Guid.CreateVersion7(freshTime);

        Guid oldDelivery1Id = Guid.CreateVersion7(oldTime);
        Guid oldDelivery2Id = Guid.CreateVersion7(oldTime.AddMinutes(1));
        Guid oldDelivery3Id = Guid.CreateVersion7(oldTime.AddMinutes(2));
        Guid oldPendingDeliveryId = Guid.CreateVersion7(oldTime.AddMinutes(3));
        Guid oldSourceForFreshReplayId = Guid.CreateVersion7(oldTime.AddMinutes(4));
        Guid freshReplayDeliveryId = Guid.CreateVersion7(freshTime);
        Guid freshDeliveryId = Guid.CreateVersion7(freshTime.AddMinutes(1));

        await using (var setupScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var tenant = new Tenant { Id = Guid.CreateVersion7(oldTime), Name = "Retention Tenant", CreatedAt = oldTime };
            var endpoint = new WebhookEndpoint
            {
                Id = Guid.CreateVersion7(oldTime),
                TenantId = tenant.Id,
                TargetUri = new Uri("https://example.com/retention"),
                EventTypes = ["*"],
                SecretProtected = "protected",
                Status = EndpointStatus.Active,
                MaxConcurrency = 8,
                CreatedAt = oldTime,
                UpdatedAt = oldTime
            };

            db.Tenants.Add(tenant);
            db.Endpoints.Add(endpoint);

            db.Events.AddRange(
                new WebhookEvent { Id = oldEvent1Id, TenantId = tenant.Id, EventType = "r.1", Payload = "{}", CreatedAt = oldTime },
                new WebhookEvent { Id = oldEvent2Id, TenantId = tenant.Id, EventType = "r.2", Payload = "{}", CreatedAt = oldTime },
                new WebhookEvent { Id = oldEvent3Id, TenantId = tenant.Id, EventType = "r.3", Payload = "{}", CreatedAt = oldTime },
                new WebhookEvent { Id = oldEventWithFreshReplayId, TenantId = tenant.Id, EventType = "r.replay", Payload = "{}", CreatedAt = oldTime },
                new WebhookEvent { Id = freshEventId, TenantId = tenant.Id, EventType = "r.fresh", Payload = "{}", CreatedAt = freshTime });

            db.Deliveries.AddRange(
                new Delivery
                {
                    Id = oldDelivery1Id,
                    TenantId = tenant.Id,
                    EventId = oldEvent1Id,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    CreatedAt = oldTime,
                    CompletedAt = oldTime.AddSeconds(1)
                },
                new Delivery
                {
                    Id = oldDelivery2Id,
                    TenantId = tenant.Id,
                    EventId = oldEvent2Id,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Failed,
                    AttemptCount = 8,
                    CreatedAt = oldTime,
                    CompletedAt = oldTime.AddMinutes(5)
                },
                new Delivery
                {
                    Id = oldDelivery3Id,
                    TenantId = tenant.Id,
                    EventId = oldEvent3Id,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    CreatedAt = oldTime,
                    CompletedAt = oldTime.AddSeconds(2)
                },
                new Delivery
                {
                    Id = oldPendingDeliveryId,
                    TenantId = tenant.Id,
                    EventId = oldEvent1Id,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Pending,
                    AttemptCount = 0,
                    NextAttemptAt = oldTime,
                    CreatedAt = oldTime
                },
                new Delivery
                {
                    Id = oldSourceForFreshReplayId,
                    TenantId = tenant.Id,
                    EventId = oldEventWithFreshReplayId,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Failed,
                    AttemptCount = 8,
                    CreatedAt = oldTime,
                    CompletedAt = oldTime.AddMinutes(1)
                },
                new Delivery
                {
                    Id = freshReplayDeliveryId,
                    TenantId = tenant.Id,
                    EventId = oldEventWithFreshReplayId,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    ReplayOf = oldSourceForFreshReplayId,
                    CreatedAt = freshTime,
                    CompletedAt = freshTime.AddSeconds(1)
                },
                new Delivery
                {
                    Id = freshDeliveryId,
                    TenantId = tenant.Id,
                    EventId = freshEventId,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    CreatedAt = freshTime,
                    CompletedAt = freshTime.AddSeconds(1)
                });

            db.DeliveryAttempts.AddRange(
                new DeliveryAttempt
                {
                    Id = Guid.CreateVersion7(oldTime),
                    DeliveryId = oldDelivery1Id,
                    AttemptNo = 1,
                    StartedAt = oldTime,
                    DurationMs = 15,
                    StatusCode = 200
                },
                new DeliveryAttempt
                {
                    Id = Guid.CreateVersion7(freshTime),
                    DeliveryId = freshDeliveryId,
                    AttemptNo = 1,
                    StartedAt = freshTime,
                    DurationMs = 20,
                    StatusCode = 200
                });

            await db.SaveChangesAsync();
        }

        await using (var runScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = runScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var timeProvider = new FakeTimeProvider(start);
            var cleanup = new RetentionCleanupService(
                db,
                Options.Create(new Core.Options.RetentionOptions { Days = 30, BatchSize = 2, IntervalMinutes = 60 }),
                timeProvider,
                NullLogger<RetentionCleanupService>.Instance);

            var result = await cleanup.CleanupAsync();

            // 4 old completed deliveries (oldDelivery1, oldDelivery2, oldDelivery3, oldSourceForFreshReplay) deleted across 2-item batches.
            result.DeletedDeliveries.ShouldBe(4);
            // Only oldEvent2 and oldEvent3 have no remaining deliveries (oldEvent1 still has oldPendingDelivery; oldEventWithFreshReplay still has freshReplayDelivery).
            result.DeletedEvents.ShouldBe(2);
        }

        await using (var verifyScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();

            var remainingDeliveryIds = await db.Deliveries.Select(d => d.Id).ToListAsync();
            remainingDeliveryIds.ShouldBe([oldPendingDeliveryId, freshReplayDeliveryId, freshDeliveryId], ignoreOrder: true);

            // ReplayOf on freshReplayDelivery must be nulled via ON DELETE SET NULL when oldSourceForFreshReplay was deleted.
            var freshReplay = await db.Deliveries.SingleAsync(d => d.Id == freshReplayDeliveryId);
            freshReplay.ReplayOf.ShouldBeNull();

            var remainingEventIds = await db.Events.Select(e => e.Id).ToListAsync();
            remainingEventIds.ShouldBe([oldEvent1Id, oldEventWithFreshReplayId, freshEventId], ignoreOrder: true);

            var remainingAttemptDeliveryIds = await db.DeliveryAttempts.Select(a => a.DeliveryId).ToListAsync();
            remainingAttemptDeliveryIds.ShouldBe([freshDeliveryId]);
        }
    }

    [Fact]
    public async Task CleanupAsync_TwoConcurrentWorkers_DeletesAllOldDataWithoutDeadlocksOrErrors()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var oldTime = start.AddDays(-35);
        var freshTime = start.AddDays(-5);

        const int oldCount = 600;
        const int freshCount = 100;

        await using (var setupScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var tenant = new Tenant { Id = Guid.CreateVersion7(oldTime), Name = "Concurrent Retention Tenant", CreatedAt = oldTime };
            var endpoint = new WebhookEndpoint
            {
                Id = Guid.CreateVersion7(oldTime),
                TenantId = tenant.Id,
                TargetUri = new Uri("https://example.com/concurrent-retention"),
                EventTypes = ["*"],
                SecretProtected = "protected",
                Status = EndpointStatus.Active,
                MaxConcurrency = 8,
                CreatedAt = oldTime,
                UpdatedAt = oldTime
            };

            db.Tenants.Add(tenant);
            db.Endpoints.Add(endpoint);

            var events = new List<WebhookEvent>(oldCount + freshCount);
            var deliveries = new List<Delivery>(oldCount + freshCount);
            var attempts = new List<DeliveryAttempt>(oldCount);

            Guid? previousOldDeliveryId = null;
            for (var i = 0; i < oldCount; i++)
            {
                var ts = oldTime.AddSeconds(i);
                var evId = Guid.CreateVersion7(ts);
                var delId = Guid.CreateVersion7(ts);
                events.Add(new WebhookEvent
                {
                    Id = evId,
                    TenantId = tenant.Id,
                    EventType = "ret.old",
                    Payload = "{}",
                    CreatedAt = ts
                });
                deliveries.Add(new Delivery
                {
                    Id = delId,
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = endpoint.Id,
                    Status = i % 2 == 0 ? DeliveryStatus.Succeeded : DeliveryStatus.Failed,
                    AttemptCount = 1,
                    ReplayOf = i % 3 == 0 ? previousOldDeliveryId : null,
                    CreatedAt = ts,
                    CompletedAt = ts.AddSeconds(1)
                });
                attempts.Add(new DeliveryAttempt
                {
                    Id = Guid.CreateVersion7(ts),
                    DeliveryId = delId,
                    AttemptNo = 1,
                    StartedAt = ts,
                    DurationMs = 10,
                    StatusCode = 200
                });
                previousOldDeliveryId = delId;
            }

            for (var i = 0; i < freshCount; i++)
            {
                var ts = freshTime.AddSeconds(i);
                var evId = Guid.CreateVersion7(ts);
                events.Add(new WebhookEvent
                {
                    Id = evId,
                    TenantId = tenant.Id,
                    EventType = "ret.fresh",
                    Payload = "{}",
                    CreatedAt = ts
                });
                deliveries.Add(new Delivery
                {
                    Id = Guid.CreateVersion7(ts),
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    CreatedAt = ts,
                    CompletedAt = ts.AddSeconds(1)
                });
            }

            db.Events.AddRange(events);
            db.Deliveries.AddRange(deliveries);
            db.DeliveryAttempts.AddRange(attempts);
            await db.SaveChangesAsync();
        }

        var options = Options.Create(new Core.Options.RetentionOptions { Days = 30, BatchSize = 50, IntervalMinutes = 60 });
        var timeProvider = new FakeTimeProvider(start);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var worker1Task = Task.Run(async () =>
        {
            await using var scope = _fixture.Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var cleanup = new RetentionCleanupService(db, options, timeProvider, NullLogger<RetentionCleanupService>.Instance);
            await barrier.Task;
            return await cleanup.CleanupAsync();
        });

        var worker2Task = Task.Run(async () =>
        {
            await using var scope = _fixture.Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var cleanup = new RetentionCleanupService(db, options, timeProvider, NullLogger<RetentionCleanupService>.Instance);
            await barrier.Task;
            return await cleanup.CleanupAsync();
        });

        barrier.SetResult();
        var results = await Task.WhenAll(worker1Task, worker2Task);

        (results[0].DeletedDeliveries + results[1].DeletedDeliveries).ShouldBe(oldCount);
        (results[0].DeletedEvents + results[1].DeletedEvents).ShouldBe(oldCount);

        Guid tenantId;
        Guid endpointId;
        await using (var verifyScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var cutoff = start.AddDays(-30);

            (await db.Deliveries.CountAsync(d => d.CreatedAt < cutoff)).ShouldBe(0);
            (await db.Events.CountAsync(e => e.CreatedAt < cutoff)).ShouldBe(0);
            (await db.Deliveries.CountAsync()).ShouldBe(freshCount);
            (await db.Events.CountAsync()).ShouldBe(freshCount);
            (await db.DeliveryAttempts.CountAsync()).ShouldBe(0);

            var ep = await db.Endpoints.AsNoTracking().SingleAsync();
            tenantId = ep.TenantId;
            endpointId = ep.Id;
        }

        // Seed one more old completed delivery and verify a third CleanupAsync call acquires the advisory lock cleanly.
        await using (var extraScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = extraScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var extraTs = oldTime.AddSeconds(-10);
            var extraEvId = Guid.CreateVersion7(extraTs);
            db.Events.Add(new WebhookEvent
            {
                Id = extraEvId,
                TenantId = tenantId,
                EventType = "ret.extra",
                Payload = "{}",
                CreatedAt = extraTs
            });
            db.Deliveries.Add(new Delivery
            {
                Id = Guid.CreateVersion7(extraTs),
                TenantId = tenantId,
                EventId = extraEvId,
                EndpointId = endpointId,
                Status = DeliveryStatus.Succeeded,
                AttemptCount = 1,
                CreatedAt = extraTs,
                CompletedAt = extraTs.AddSeconds(1)
            });
            await db.SaveChangesAsync();

            var cleanup = new RetentionCleanupService(db, options, timeProvider, NullLogger<RetentionCleanupService>.Instance);
            var extraResult = await cleanup.CleanupAsync();
            extraResult.DeletedDeliveries.ShouldBe(1);
            extraResult.DeletedEvents.ShouldBe(1);
        }
    }

    [Fact]
    public async Task Explain_RetentionQueries_UseRetentionIndexesAndLockRows()
    {
        var cutoff = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await using (var disableSeq = new NpgsqlCommand("SET LOCAL enable_seqscan = off;", conn, tx))
        {
            await disableSeq.ExecuteNonQueryAsync();
        }

        await using (var deliveriesExplain = new NpgsqlCommand($"EXPLAIN {RetentionCleanupService.DeleteDeliveriesBatchSql}", conn, tx))
        {
            deliveriesExplain.Parameters.Add(new NpgsqlParameter("cutoff", NpgsqlDbType.TimestampTz) { Value = cutoff });
            deliveriesExplain.Parameters.Add(new NpgsqlParameter("batch_size", NpgsqlDbType.Integer) { Value = 1000 });

            var lines = new List<string>();
            await using var reader = await deliveriesExplain.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }

            var plan = string.Join('\n', lines);
            _output.WriteLine("EXPLAIN DeleteDeliveriesBatchSql:\n" + plan);
            plan.ShouldContain("LockRows");
            plan.ShouldContain("ix_deliveries_retention");
        }

        await using (var eventsExplain = new NpgsqlCommand($"EXPLAIN {RetentionCleanupService.DeleteEventsBatchSql}", conn, tx))
        {
            eventsExplain.Parameters.Add(new NpgsqlParameter("cutoff", NpgsqlDbType.TimestampTz) { Value = cutoff });
            eventsExplain.Parameters.Add(new NpgsqlParameter("batch_size", NpgsqlDbType.Integer) { Value = 1000 });

            var lines = new List<string>();
            await using var reader = await eventsExplain.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }

            var plan = string.Join('\n', lines);
            _output.WriteLine("EXPLAIN DeleteEventsBatchSql:\n" + plan);
            plan.ShouldContain("LockRows");
            plan.ShouldContain("ix_events_created_at");
        }

        await tx.RollbackAsync();
    }

    [Fact]
    public async Task RetentionWorker_TimerTicksAndRecoversFromCycleException_DeletesOldDataOnSubsequentCycle()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var oldTime = start.AddDays(-35);
        var freshTime = start.AddDays(-5);

        Guid oldEventId = Guid.CreateVersion7(oldTime);
        Guid freshEventId = Guid.CreateVersion7(freshTime);
        Guid oldDeliveryId = Guid.CreateVersion7(oldTime);
        Guid freshDeliveryId = Guid.CreateVersion7(freshTime);

        await using (var setupScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var tenant = new Tenant { Id = Guid.CreateVersion7(oldTime), Name = "Worker Retention Tenant", CreatedAt = oldTime };
            var endpoint = new WebhookEndpoint
            {
                Id = Guid.CreateVersion7(oldTime),
                TenantId = tenant.Id,
                TargetUri = new Uri("https://example.com/worker-retention"),
                EventTypes = ["*"],
                SecretProtected = "protected",
                Status = EndpointStatus.Active,
                MaxConcurrency = 8,
                CreatedAt = oldTime,
                UpdatedAt = oldTime
            };

            db.Tenants.Add(tenant);
            db.Endpoints.Add(endpoint);
            db.Events.AddRange(
                new WebhookEvent { Id = oldEventId, TenantId = tenant.Id, EventType = "ret.old", Payload = "{}", CreatedAt = oldTime },
                new WebhookEvent { Id = freshEventId, TenantId = tenant.Id, EventType = "ret.fresh", Payload = "{}", CreatedAt = freshTime });
            db.Deliveries.AddRange(
                new Delivery
                {
                    Id = oldDeliveryId,
                    TenantId = tenant.Id,
                    EventId = oldEventId,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    CreatedAt = oldTime,
                    CompletedAt = oldTime.AddSeconds(1)
                },
                new Delivery
                {
                    Id = freshDeliveryId,
                    TenantId = tenant.Id,
                    EventId = freshEventId,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    CreatedAt = freshTime,
                    CompletedAt = freshTime.AddSeconds(1)
                });
            db.DeliveryAttempts.AddRange(
                new DeliveryAttempt
                {
                    Id = Guid.CreateVersion7(oldTime),
                    DeliveryId = oldDeliveryId,
                    AttemptNo = 1,
                    StartedAt = oldTime,
                    DurationMs = 15,
                    StatusCode = 200
                },
                new DeliveryAttempt
                {
                    Id = Guid.CreateVersion7(freshTime),
                    DeliveryId = freshDeliveryId,
                    AttemptNo = 1,
                    StartedAt = freshTime,
                    DurationMs = 20,
                    StatusCode = 200
                });

            await db.SaveChangesAsync();
        }

        var fakeTime = new FakeTimeProvider(start);
        var trackingTime = new TimerTrackingTimeProvider(fakeTime, TimeSpan.FromMinutes(60));
        var failureInterceptor = new ControlledOpenFailureInterceptor();
        var logSink = new TestLogSink();

        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = _fixture.ConnectionString,
            ["Retention:Days"] = "30",
            ["Retention:BatchSize"] = "10",
            ["Retention:IntervalMinutes"] = "60",
            ["Worker:DatabaseReadyRetrySeconds"] = "1"
        });

        builder.Services.RemoveAll<TimeProvider>();
        builder.Services.AddSingleton<TimeProvider>(trackingTime);

        builder.Services.RemoveAll<IHostedService>();
        builder.Services.AddHostedService<RetentionWorker>();

        builder.Services.AddDbContext<HookRelayDbContext>((_, options) =>
        {
            options.AddInterceptors(failureInterceptor);
        });

        builder.Services.RemoveAll<ILoggerFactory>();
        builder.Services.RemoveAll<ILoggerProvider>();
        builder.Services.AddSerilog(
            (_, loggerConfiguration) => loggerConfiguration
                .MinimumLevel.Information()
                .Enrich.FromLogContext()
                .WriteTo.Sink(logSink),
            preserveStaticLogger: true);

        using var host = builder.Build();
        await host.StartAsync();

        try
        {
            // Wait until DatabaseSchemaWaiter completes and RetentionWorker creates PeriodicTimer before advancing time or arming failure.
            await trackingTime.PeriodicTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(10));

            failureInterceptor.ArmFailures(1);
            fakeTime.Advance(TimeSpan.FromMinutes(60));

            await failureInterceptor.FailureTriggered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(
                () => Task.FromResult(logSink.DetailedEntries.Any(e =>
                    e.Level == LogEventLevel.Error
                    && e.Message.Contains("Retention cleanup cycle failed", StringComparison.Ordinal))),
                TimeSpan.FromSeconds(10),
                "RetentionWorker did not log the failed retention cleanup cycle.");

            await using (var midScope = _fixture.Factory.Services.CreateAsyncScope())
            {
                var db = midScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
                (await db.Deliveries.CountAsync()).ShouldBe(2);
                (await db.Events.CountAsync()).ShouldBe(2);
                (await db.DeliveryAttempts.CountAsync()).ShouldBe(2);
            }

            fakeTime.Advance(TimeSpan.FromMinutes(60));

            await WaitUntilAsync(async () =>
            {
                await using var checkScope = _fixture.Factory.Services.CreateAsyncScope();
                var db = checkScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
                return await db.Deliveries.CountAsync() == 1
                    && await db.Events.CountAsync() == 1
                    && await db.DeliveryAttempts.CountAsync() == 1;
            }, TimeSpan.FromSeconds(10), "RetentionWorker did not delete old data on the subsequent timer tick.");

            await using (var verifyScope = _fixture.Factory.Services.CreateAsyncScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
                (await db.Deliveries.Select(d => d.Id).ToListAsync()).ShouldBe([freshDeliveryId]);
                (await db.Events.Select(e => e.Id).ToListAsync()).ShouldBe([freshEventId]);
                (await db.DeliveryAttempts.Select(a => a.DeliveryId).ToListAsync()).ShouldBe([freshDeliveryId]);
            }
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout, string failureMessage)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException(failureMessage);
    }

    private sealed class TimerTrackingTimeProvider(FakeTimeProvider inner, TimeSpan targetPeriod) : TimeProvider
    {
        public TaskCompletionSource PeriodicTimerCreated { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            if (period == targetPeriod)
            {
                PeriodicTimerCreated.TrySetResult();
            }

            return timer;
        }
    }

    private sealed class ControlledOpenFailureInterceptor : DbConnectionInterceptor
    {
        private int _remainingFailures;

        public TaskCompletionSource FailureTriggered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ArmFailures(int count) => Interlocked.Exchange(ref _remainingFailures, count);

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Decrement(ref _remainingFailures) >= 0)
            {
                FailureTriggered.TrySetResult();
                throw new InvalidOperationException("Simulated transient retention DB failure.");
            }

            Interlocked.CompareExchange(ref _remainingFailures, 0, -1);
            return base.ConnectionOpeningAsync(connection, eventData, result, cancellationToken);
        }
    }
}

