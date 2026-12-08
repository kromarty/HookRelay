using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Infrastructure.Persistence;
using HookRelay.Verification;
using HookRelay.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class ReliabilityTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;

    public ReliabilityTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync()
    {
        _fixture.Factory.LogSink.Clear();
        return _fixture.Factory.ResetDatabaseAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> CreateLocalDeliveryApiFactory() =>
        _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Delivery:AllowHttp", "true");
            builder.UseSetting("Delivery:AllowPrivateNetworks", "true");
        });

    private IHost BuildWorkerHost(IDictionary<string, string?>? overrides = null)
    {
        var builder = WorkerHost.CreateBuilder();
        var config = new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = _fixture.ConnectionString,
            ["Delivery:AllowHttp"] = "true",
            ["Delivery:AllowPrivateNetworks"] = "true",
            ["Worker:ClaimPollIntervalMilliseconds"] = "25",
            ["Worker:ProbePollIntervalMilliseconds"] = "50",
            ["Worker:DatabaseReadyRetrySeconds"] = "1"
        };

        if (overrides is not null)
        {
            foreach (var kvp in overrides)
            {
                config[kvp.Key] = kvp.Value;
            }
        }

        builder.Configuration.AddInMemoryCollection(config);
        return builder.Build();
    }

    private static async Task<(WebApplication App, Uri BaseUri)> StartMultiRouteReceiverAsync(
        Action<WebApplication> mapRoutes)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        mapRoutes(app);
        await app.StartAsync();

        var baseAddress = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();

        return (app, new Uri(baseAddress));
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

    [Fact]
    public async Task EndpointConcurrencyLimit_MaxConcurrency2_CapsInFlightAndDoesNotBlockOtherEndpoints()
    {
        var slowActive = 0;
        var slowMaxObserved = 0;
        var slowCompleted = 0;
        var fastCompleted = 0;
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (receiverApp, baseUri) = await StartMultiRouteReceiverAsync(app =>
        {
            app.MapPost("/slow", async ctx =>
            {
                var current = Interlocked.Increment(ref slowActive);
                while (true)
                {
                    var prevMax = Volatile.Read(ref slowMaxObserved);
                    if (current <= prevMax || Interlocked.CompareExchange(ref slowMaxObserved, current, prevMax) == prevMax)
                    {
                        break;
                    }
                }

                try
                {
                    await releaseSlow.Task.WaitAsync(ctx.RequestAborted);
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                }
                finally
                {
                    Interlocked.Decrement(ref slowActive);
                    Interlocked.Increment(ref slowCompleted);
                }
            });

            app.MapPost("/fast", () =>
            {
                Interlocked.Increment(ref fastCompleted);
                return Results.Ok();
            });
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Concurrency Limit Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var slowEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(new Uri(baseUri, "/slow").ToString(), "Slow EP", ["slow.*"], 2, true));
        slowEpResp.EnsureSuccessStatusCode();

        using var fastEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(new Uri(baseUri, "/fast").ToString(), "Fast EP", ["fast.*"], 8, true));
        fastEpResp.EnsureSuccessStatusCode();

        // Enqueue 8 slow events first, then 6 fast events.
        for (var i = 0; i < 8; i++)
        {
            using var resp = await client.PostAsJsonAsync("/v1/events", new { eventType = "slow.job", payload = new { i } });
            resp.EnsureSuccessStatusCode();
        }

        for (var i = 0; i < 6; i++)
        {
            using var resp = await client.PostAsJsonAsync("/v1/events", new { eventType = "fast.job", payload = new { i } });
            resp.EnsureSuccessStatusCode();
        }

        // SenderConcurrency=4 is small enough that without LATERAL admission control, 8 slow deliveries would starve fast deliveries.
        using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:ClaimBatchSize"] = "20",
            ["Delivery:SenderConcurrency"] = "4"
        });

        await workerHost.StartAsync();

        // Fast deliveries must complete even while slow deliveries are blocked at the receiver.
        await WaitUntilAsync(
            () => Task.FromResult(Volatile.Read(ref fastCompleted) == 6 && Volatile.Read(ref slowActive) == 2),
            TimeSpan.FromSeconds(15),
            "Fast deliveries were blocked or slow endpoint did not reach concurrency 2.");

        // Give worker another moment to ensure slowActive never climbs above 2.
        await Task.Delay(150);
        Volatile.Read(ref slowMaxObserved).ShouldBe(2);

        releaseSlow.SetResult();

        await WaitUntilAsync(
            () => Task.FromResult(Volatile.Read(ref slowCompleted) == 8),
            TimeSpan.FromSeconds(15),
            "Slow deliveries did not finish after release.");

        await workerHost.StopAsync(CancellationToken.None);

        Volatile.Read(ref slowMaxObserved).ShouldBe(2);
        Volatile.Read(ref fastCompleted).ShouldBe(6);
    }

    [Fact]
    public async Task GracefulShutdown_DrainsInFlightAndReleasesUnstartedAndTimedOutLeases()
    {
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCounter = 0;

        var (receiverApp, baseUri) = await StartMultiRouteReceiverAsync(app =>
        {
            app.MapPost("/hook", async ctx =>
            {
                var n = Interlocked.Increment(ref requestCounter);
                if (n == 1)
                {
                    firstRequestStarted.TrySetResult();
                    await allowFirstToFinish.Task.WaitAsync(ctx.RequestAborted);
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    return;
                }

                // Second test scenario uses a hanging request to exercise drain timeout release.
                await Task.Delay(TimeSpan.FromSeconds(10), ctx.RequestAborted);
                ctx.Response.StatusCode = StatusCodes.Status200OK;
            });
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Graceful Shutdown Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(new Uri(baseUri, "/hook").ToString(), "Shutdown EP", ["*"], 2, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var ev1Resp = await client.PostAsJsonAsync("/v1/events", new { eventType = "shutdown.in_flight", payload = new { n = 1 } });
        var ev1 = (await ev1Resp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var ev2Resp = await client.PostAsJsonAsync("/v1/events", new { eventType = "shutdown.unstarted", payload = new { n = 2 } });
        var ev2 = (await ev2Resp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        // SenderConcurrency=1 while MaxConcurrency=2 and ClaimBatchSize=10 ensures both deliveries are claimed,
        // #1 enters HTTP while #2 stays unstarted in the bounded channel.
        using var worker1 = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:ClaimBatchSize"] = "10",
            ["Delivery:SenderConcurrency"] = "1",
            ["Delivery:RequestTimeoutSeconds"] = "10",
            ["Delivery:LeaseSeconds"] = "60",
            ["Worker:ShutdownDrainTimeoutSeconds"] = "5"
        });

        await worker1.StartAsync();
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await WaitUntilAsync(async () =>
        {
            await using var scope = apiFactory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var unstarted = await db.Deliveries.AsNoTracking().SingleAsync(d => d.EventId == ev2.EventId);
            return unstarted.Status == DeliveryStatus.InFlight;
        }, TimeSpan.FromSeconds(10), "Second delivery was not claimed into channel.");

        // Trigger graceful stop while request #1 is in flight and #2 is unstarted in the channel, then let #1 finish.
        var stopTask = worker1.StopAsync(CancellationToken.None);
        await Task.Delay(100);
        allowFirstToFinish.SetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(10));

        await using (var part1Verify = apiFactory.Services.CreateAsyncScope())
        {
            var db = part1Verify.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var d1 = await db.Deliveries.AsNoTracking().SingleAsync(d => d.EventId == ev1.EventId);
            d1.Status.ShouldBe(DeliveryStatus.Succeeded);
            d1.AttemptCount.ShouldBe(1);

            var d2 = await db.Deliveries.AsNoTracking().SingleAsync(d => d.EventId == ev2.EventId);
            d2.Status.ShouldBe(DeliveryStatus.Pending);
            d2.AttemptCount.ShouldBe(0);
            d2.LockedBy.ShouldBeNull();
            d2.LockedUntil.ShouldBeNull();
            (await db.DeliveryAttempts.CountAsync(a => a.DeliveryId == d2.Id)).ShouldBe(0);

            // Clear unstarted pending delivery so Part 2 probe claims ev3 cleanly.
            await db.Deliveries
                .Where(d => d.Id == d2.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeliveryStatus.Succeeded).SetProperty(d => d.NextAttemptAt, (DateTimeOffset?)null));
        }

        // Part 2: Probe delivery exceeds ShutdownDrainTimeoutSeconds (1s) -> lease and probe_locked_until must be released with backoff + shutdown_timeout attempt.
        await using (var scope = apiFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            await db.Endpoints
                .Where(e => e.Id == endpoint.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.Status, EndpointStatus.CircuitOpen)
                    .SetProperty(e => e.CircuitOpenUntil, DateTimeOffset.UtcNow.AddMinutes(-1))
                    .SetProperty(e => e.CircuitTrips, 1));
        }

        using var ev3Resp = await client.PostAsJsonAsync("/v1/events", new { eventType = "shutdown.probe", payload = new { n = 3 } });
        var ev3 = (await ev3Resp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var worker2 = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:RequestTimeoutSeconds"] = "10",
            ["Delivery:LeaseSeconds"] = "60",
            ["Delivery:BackoffBaseSeconds"] = "30.0",
            ["Delivery:BackoffJitter"] = "0.0",
            ["Delivery:MaxAttempts"] = "8",
            ["Worker:ShutdownDrainTimeoutSeconds"] = "1"
        });

        await worker2.StartAsync();

        await WaitUntilAsync(async () =>
        {
            await using var scope = apiFactory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var d = await db.Deliveries.AsNoTracking().SingleAsync(x => x.EventId == ev3.EventId);
            return d.Status == DeliveryStatus.InFlight;
        }, TimeSpan.FromSeconds(10), "Probe delivery was not claimed.");

        var beforeStop = DateTimeOffset.UtcNow;
        await worker2.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        await using (var verifyScope = apiFactory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var delivery = await db.Deliveries.AsNoTracking().SingleAsync(x => x.EventId == ev3.EventId);
            delivery.Status.ShouldBe(DeliveryStatus.Pending);
            delivery.AttemptCount.ShouldBe(1);
            delivery.LockedBy.ShouldBeNull();
            delivery.LockedUntil.ShouldBeNull();
            delivery.LastError.ShouldBe("shutdown_timeout");
            delivery.NextAttemptAt.ShouldNotBeNull();
            delivery.NextAttemptAt.Value.ShouldBeGreaterThan(beforeStop.AddSeconds(20));

            var attempt = await db.DeliveryAttempts.AsNoTracking().SingleAsync(a => a.DeliveryId == delivery.Id);
            attempt.AttemptNo.ShouldBe(1);
            attempt.Error.ShouldBe("shutdown_timeout");

            var ep = await db.Endpoints.AsNoTracking().SingleAsync(x => x.Id == endpoint.Id);
            ep.ProbeLockedUntil.ShouldBeNull();
        }
    }

    [Fact]
    public async Task GracefulShutdown_TimedOutOnFinalAttempt_MovesToFailedWithoutExceedingMaxAttempts()
    {
        var requestReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (receiverApp, baseUri) = await StartMultiRouteReceiverAsync(app =>
        {
            app.MapPost("/hook", async ctx =>
            {
                requestReached.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ctx.RequestAborted);
                ctx.Response.StatusCode = StatusCodes.Status200OK;
            });
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Final Shutdown Timeout Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(new Uri(baseUri, "/hook").ToString(), "Final Timeout EP", ["*"], 4, true));
        epResp.EnsureSuccessStatusCode();

        using var evResp = await client.PostAsJsonAsync("/v1/events", new { eventType = "shutdown.final", payload = new { n = 1 } });
        var ev = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var worker = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:RequestTimeoutSeconds"] = "10",
            ["Delivery:LeaseSeconds"] = "60",
            ["Delivery:MaxAttempts"] = "1",
            ["Worker:ShutdownDrainTimeoutSeconds"] = "1"
        });

        await worker.StartAsync();
        await requestReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        await using (var verifyScope = apiFactory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var delivery = await db.Deliveries.AsNoTracking().SingleAsync(d => d.EventId == ev.EventId);
            delivery.Status.ShouldBe(DeliveryStatus.Failed);
            delivery.AttemptCount.ShouldBe(1);
            delivery.CompletedAt.ShouldNotBeNull();
            delivery.NextAttemptAt.ShouldBeNull();
            delivery.LockedBy.ShouldBeNull();
            delivery.LockedUntil.ShouldBeNull();
            delivery.LastError.ShouldBe("shutdown_timeout");

            var attempt = await db.DeliveryAttempts.AsNoTracking().SingleAsync(a => a.DeliveryId == delivery.Id);
            attempt.AttemptNo.ShouldBe(1);
            attempt.Error.ShouldBe("shutdown_timeout");
        }

        using var secondWorker = BuildWorkerHost(new Dictionary<string, string?> { ["Delivery:MaxAttempts"] = "1" });
        await using var claimScope = secondWorker.Services.CreateAsyncScope();
        var claimer = claimScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
        (await claimer.ClaimBatchAsync("w-check", 10)).ShouldBeEmpty();
    }

    [Fact]
    public async Task PoisonDelivery_ExpiredLeaseAtMaxAttempts_NotReclaimedAndMovedToFailed()
    {
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Poison Delivery Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var activeEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/poison-active", "Active Poison", ["*"], 4, true));
        var activeEp = (await activeEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var circuitEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/poison-circuit", "Circuit Poison", ["*"], 4, true));
        var circuitEp = (await circuitEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var now = DateTimeOffset.UtcNow;
        var evId = Guid.CreateVersion7(now);
        var activeDeliveryId = Guid.CreateVersion7(now);
        var circuitDeliveryId = Guid.CreateVersion7(now.AddMilliseconds(1));

        await using (var setupScope = apiFactory.Services.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            await db.Endpoints
                .Where(e => e.Id == circuitEp.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.Status, EndpointStatus.CircuitOpen)
                    .SetProperty(e => e.CircuitOpenUntil, now.AddMinutes(-1))
                    .SetProperty(e => e.CircuitTrips, 1));

            db.Events.Add(new WebhookEvent
            {
                Id = evId,
                TenantId = tenant.Id,
                EventType = "poison.crash",
                Payload = """{"poison":true}""",
                CreatedAt = now
            });

            db.Deliveries.AddRange(
                new Delivery
                {
                    Id = activeDeliveryId,
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = activeEp.Id,
                    Status = DeliveryStatus.InFlight,
                    AttemptCount = 3,
                    LockedBy = "crashed-worker",
                    LockedUntil = now.AddMinutes(-1),
                    CreatedAt = now
                },
                new Delivery
                {
                    Id = circuitDeliveryId,
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = circuitEp.Id,
                    Status = DeliveryStatus.InFlight,
                    AttemptCount = 3,
                    LockedBy = "crashed-worker",
                    LockedUntil = now.AddMinutes(-1),
                    CreatedAt = now
                });

            await db.SaveChangesAsync();
        }

        using var worker = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:MaxAttempts"] = "3"
        });

        await using (var claimScope = worker.Services.CreateAsyncScope())
        {
            var claimer = claimScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            (await claimer.ClaimBatchAsync("w-next", 10)).ShouldBeEmpty();
            (await claimer.ClaimProbesAsync("w-next", 10)).ShouldBeEmpty();

            var failedCount = await claimer.FailExpiredMaxAttemptDeliveriesAsync(50);
            failedCount.ShouldBe(2);
        }

        await using (var verifyScope = apiFactory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var deliveries = await db.Deliveries.AsNoTracking()
                .Where(d => d.Id == activeDeliveryId || d.Id == circuitDeliveryId)
                .ToListAsync();

            deliveries.Count.ShouldBe(2);
            deliveries.ShouldAllBe(d =>
                d.Status == DeliveryStatus.Failed
                && d.AttemptCount == 3
                && d.LastError == "lease_expired_max_attempts"
                && d.CompletedAt != null
                && d.LockedBy == null
                && d.LockedUntil == null);
        }
    }

    [Fact]
    public async Task CrashRecovery_HardAbortWithoutGracefulRelease_SecondWorkerDeliversAfterLeaseExpires()
    {
        var receivedAttemptHeaders = new ConcurrentQueue<(string DeliveryId, string Attempt)>();
        var firstHitReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hits = 0;

        var (receiverApp, baseUri) = await StartMultiRouteReceiverAsync(app =>
        {
            app.MapPost("/hook", async ctx =>
            {
                var current = Interlocked.Increment(ref hits);
                var deliveryId = ctx.Request.Headers[HookRelayHeaders.Id].ToString();
                var attempt = ctx.Request.Headers[HookRelayHeaders.Attempt].ToString();

                if (current == 1)
                {
                    firstHitReached.TrySetResult();
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
                    }
                    catch (OperationCanceledException)
                    {
                        // Worker 1 was hard-aborted.
                    }

                    return;
                }

                receivedAttemptHeaders.Enqueue((deliveryId, attempt));
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await ctx.Response.WriteAsync("recovered", ctx.RequestAborted);
            });
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Crash Recovery Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(new Uri(baseUri, "/hook").ToString(), "Crash EP", ["*"], 8, true));
        epResp.EnsureSuccessStatusCode();

        using var evResp = await client.PostAsJsonAsync("/v1/events", new { eventType = "crash.test", payload = new { ok = true } });
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        // Build Worker 1 dispatcher and run directly with a dedicated abortToken to simulate kill -9 (no graceful lease release).
        using var worker1Host = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:RequestTimeoutSeconds"] = "2",
            ["Delivery:LeaseSeconds"] = "5"
        });
        var dispatcher1 = worker1Host.Services.GetRequiredService<DeliveryDispatcher>();

        using var worker1StopCts = new CancellationTokenSource();
        using var worker1AbortCts = new CancellationTokenSource();
        var worker1RunTask = dispatcher1.RunAsync(worker1StopCts.Token, worker1AbortCts.Token);

        await firstHitReached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Hard-abort Worker 1 mid-flight without graceful release!
        await worker1AbortCts.CancelAsync();
        await worker1RunTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Confirm the delivery remained stuck in_flight locked by Worker 1 (proving ungraceful crash).
        await using (var verifyScope = apiFactory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var stuck = await db.Deliveries.AsNoTracking().SingleAsync(d => d.EventId == ingested.EventId);
            stuck.Status.ShouldBe(DeliveryStatus.InFlight);
            stuck.LockedBy.ShouldBe(dispatcher1.WorkerId);
            stuck.AttemptCount.ShouldBe(1);
        }

        // Start Worker 2; once the 5s lease expires, Worker 2 must reclaim and deliver (at-least-once).
        using var worker2Host = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:RequestTimeoutSeconds"] = "2",
            ["Delivery:LeaseSeconds"] = "5"
        });
        await worker2Host.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "succeeded";
        }, TimeSpan.FromSeconds(15), "Worker 2 did not recover delivery after lease expiration.");

        await worker2Host.StopAsync(CancellationToken.None);

        summary!.AttemptCount.ShouldBe(2);
        var delivered = receivedAttemptHeaders.ShouldHaveSingleItem();
        delivered.DeliveryId.ShouldBe(summary.Id.ToString("D"));
        delivered.Attempt.ShouldBe("2");

        using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{summary.Id}", UriKind.Relative));
        var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;
        details.Attempts.ShouldHaveSingleItem().AttemptNo.ShouldBe(2);
        details.Attempts[0].StatusCode.ShouldBe(200);
    }
}
