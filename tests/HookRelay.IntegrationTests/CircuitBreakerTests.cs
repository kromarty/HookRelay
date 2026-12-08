using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Infrastructure.Persistence;
using HookRelay.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NpgsqlTypes;
using Serilog;
using Serilog.Events;
using Shouldly;
using Xunit.Abstractions;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class CircuitBreakerTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private readonly ITestOutputHelper _output;

    public CircuitBreakerTests(PostgresContainerFixture fixture, ITestOutputHelper output)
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

    private static readonly string[] _twoWorkerIds = ["worker-1", "worker-2"];

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> CreateApiFactory(TimeProvider timeProvider) =>
        _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Delivery:AllowHttp", "true");
            builder.UseSetting("Delivery:AllowPrivateNetworks", "true");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(timeProvider);
            });
        });

    private IHost BuildWorkerHost(
        TimeProvider timeProvider,
        IDictionary<string, string?>? overrides = null,
        TestLogSink? logSink = null)
    {
        var builder = WorkerHost.CreateBuilder();
        var config = new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = _fixture.ConnectionString,
            ["Delivery:AllowHttp"] = "true",
            ["Delivery:AllowPrivateNetworks"] = "true",
            ["Delivery:BackoffBaseSeconds"] = "0.05",
            ["Delivery:BackoffFactor"] = "1.0",
            ["Delivery:BackoffCapSeconds"] = "120.0",
            ["Delivery:BackoffJitter"] = "0.0",
            ["Delivery:MaxAttempts"] = "20",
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
        builder.Services.RemoveAll<TimeProvider>();
        builder.Services.AddSingleton(timeProvider);

        if (logSink is not null)
        {
            builder.Services.RemoveAll<ILoggerFactory>();
            builder.Services.RemoveAll<ILoggerProvider>();
            builder.Services.AddSerilog(
                (_, loggerConfiguration) => loggerConfiguration
                    .MinimumLevel.Debug()
                    .Enrich.FromLogContext()
                    .WriteTo.Sink(logSink),
                preserveStaticLogger: true);
        }

        return builder.Build();
    }

    private static async Task<(WebApplication App, Uri WebhookUri)> StartHttpReceiverAsync(
        Func<HttpContext, Task> handler)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.MapPost("/webhook", handler);
        await app.StartAsync();

        var baseAddress = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();

        return (app, new Uri(new Uri(baseAddress), "/webhook"));
    }

    private static async Task<DeliveryAttemptResult> ExecuteAttemptAsync(
        IHost workerHost,
        ClaimedDelivery delivery,
        string workerId)
    {
        await using var sendScope = workerHost.Services.CreateAsyncScope();
        var sender = sendScope.ServiceProvider.GetRequiredService<WebhookSender>();
        var result = await sender.SendAsync(delivery);

        await using var writeScope = workerHost.Services.CreateAsyncScope();
        var writer = writeScope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
        var writeStatus = await writer.WriteResultAsync(delivery, workerId, result);
        writeStatus.ShouldBe(DeliveryWriteStatus.Recorded);

        return result;
    }

    [Fact]
    public async Task CircuitBreaker_ThresholdAndConcurrentHalfOpenProbeSuccess_RecoversEndpointAndDeliversQueuedEvents()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var shouldFail = true;

        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(ctx =>
        {
            ctx.Response.StatusCode = shouldFail
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateApiFactory(timeProvider);
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "CB Recovery Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "CB EP", ["*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        // Enqueue 12 events (10 will fail and open the circuit; 2 remain pending for probe + post-recovery).
        for (var i = 0; i < 12; i++)
        {
            using var evResp = await client.PostAsJsonAsync(
                "/v1/events",
                new { eventType = "cb.test", payload = new { i } });
            evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        using var workerHost = BuildWorkerHost(timeProvider);

        // Process 10 sequential failures -> opens circuit with default 300s cooldown.
        for (var i = 0; i < 10; i++)
        {
            await using var claimScope = workerHost.Services.CreateAsyncScope();
            var claimer = claimScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var claimed = await claimer.ClaimBatchAsync("worker-1", 1);
            var item = claimed.ShouldHaveSingleItem();
            var result = await ExecuteAttemptAsync(workerHost, item, "worker-1");
            result.StatusCode.ShouldBe(503);
        }

        using (var epCheck = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative)))
        {
            var details = (await epCheck.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
            details.Status.ShouldBe("circuit_open");
            details.ConsecutiveFailures.ShouldBe(10);
            details.CircuitOpenUntil.ShouldBe(start.AddSeconds(300));
        }

        // Advance past backoff of earlier failed deliveries, but still before 300s cooldown.
        timeProvider.Advance(TimeSpan.FromSeconds(150));

        await using (var preCooldownScope = workerHost.Services.CreateAsyncScope())
        {
            var claimer = preCooldownScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            (await claimer.ClaimBatchAsync("worker-1", 10)).ShouldBeEmpty();
            (await claimer.ClaimProbesAsync("worker-1", 10)).ShouldBeEmpty();
        }

        // Advance past 300s cooldown -> two concurrent workers race for the half-open probe; only 1 probe succeeds in claiming.
        timeProvider.Advance(TimeSpan.FromSeconds(151));
        shouldFail = false;

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeTasks = _twoWorkerIds.Select(async workerId =>
        {
            await using var probeScope = workerHost.Services.CreateAsyncScope();
            var claimer = probeScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            await barrier.Task;
            return await claimer.ClaimProbesAsync(workerId, 10);
        }).ToArray();

        barrier.SetResult();
        var probeBatches = await Task.WhenAll(probeTasks);

        var totalProbes = probeBatches.SelectMany(x => x).ToList();
        totalProbes.Count.ShouldBe(1);
        var probe = totalProbes[0];
        probe.IsProbe.ShouldBeTrue();
        probe.ProbeLockedUntil.ShouldNotBeNull();

        var winningWorker = probeBatches[0].Count == 1 ? "worker-1" : "worker-2";

        // Second probe claim while probe_locked_until is active must return empty.
        await using (var secondProbeScope = workerHost.Services.CreateAsyncScope())
        {
            var claimer = secondProbeScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            (await claimer.ClaimProbesAsync("worker-3", 10)).ShouldBeEmpty();
        }

        var probeResult = await ExecuteAttemptAsync(workerHost, probe, winningWorker);
        probeResult.StatusCode.ShouldBe(200);

        using (var epAfterRecover = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative)))
        {
            var details = (await epAfterRecover.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
            details.Status.ShouldBe("active");
            details.ConsecutiveFailures.ShouldBe(0);
            details.CircuitOpenUntil.ShouldBeNull();
        }

        // Now queued pending deliveries become claimable by normal ClaimBatchAsync (capped at endpoint MaxConcurrency = 8 per batch).
        await using (var postRecoveryScope = workerHost.Services.CreateAsyncScope())
        {
            var claimer = postRecoveryScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var batch1 = await claimer.ClaimBatchAsync("worker-1", 50);
            batch1.Count.ShouldBe(8);
            var batch2 = await claimer.ClaimBatchAsync("worker-1", 50);
            batch2.Count.ShouldBe(3);
        }
    }

    [Fact]
    public async Task CircuitBreaker_RepeatedProbeFailures_DoublesCooldownToCapThenDisablesOnFifthTripFailureAndPreservesPending()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var shouldFail = true;

        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(ctx =>
        {
            ctx.Response.StatusCode = shouldFail ? StatusCodes.Status500InternalServerError : StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateApiFactory(timeProvider);
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "CB Escalation Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Escalation EP", ["*"], 8, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        // 15 events: 10 to open circuit, 5 for the 5 probe attempts, plus remaining pending after disable.
        for (var i = 0; i < 16; i++)
        {
            using var evResp = await client.PostAsJsonAsync(
                "/v1/events",
                new { eventType = "cb.escalate", payload = new { i } });
            evResp.EnsureSuccessStatusCode();
        }

        using var workerHost = BuildWorkerHost(timeProvider);

        for (var i = 0; i < 10; i++)
        {
            await using var scope = workerHost.Services.CreateAsyncScope();
            var claimer = scope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var item = (await claimer.ClaimBatchAsync("worker-1", 1)).ShouldHaveSingleItem();
            await ExecuteAttemptAsync(workerHost, item, "worker-1");
        }

        // Trip 1 -> 300s, Trip 2 -> 600s, Trip 3 -> 1200s, Trip 4 -> 2400s, Trip 5 -> 3600s (cap), Probe #5 fail -> disabled
        int[] expectedCooldowns = [300, 600, 1200, 2400, 3600];

        for (var step = 0; step < expectedCooldowns.Length; step++)
        {
            using (var epRespCheck = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative)))
            {
                var epDetails = (await epRespCheck.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
                epDetails.Status.ShouldBe("circuit_open");
                epDetails.CircuitOpenUntil.ShouldBe(timeProvider.GetUtcNow().AddSeconds(expectedCooldowns[step]));
            }

            timeProvider.Advance(TimeSpan.FromSeconds(expectedCooldowns[step]));

            await using var probeScope = workerHost.Services.CreateAsyncScope();
            var claimer = probeScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var probe = (await claimer.ClaimProbesAsync("worker-1", 10)).ShouldHaveSingleItem();
            await ExecuteAttemptAsync(workerHost, probe, "worker-1");
        }

        using (var disabledResp = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative)))
        {
            var details = (await disabledResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
            details.Status.ShouldBe("disabled");
            details.DisabledReason.ShouldBe("circuit_broken");
            details.CircuitOpenUntil.ShouldBeNull();
        }

        // Remaining deliveries stay pending (not failed) while endpoint is disabled.
        await using (var dbScope = apiFactory.Services.CreateAsyncScope())
        {
            var db = dbScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var pendingCount = await db.Deliveries.CountAsync(
                d => d.EndpointId == endpoint.Id && d.Status == DeliveryStatus.Pending);
            pendingCount.ShouldBe(16);
        }

        // Re-enable via PATCH and recover.
        shouldFail = false;
        using (var patchResp = await client.PatchAsJsonAsync(
            $"/v1/endpoints/{endpoint.Id}",
            new { enabled = true }))
        {
            patchResp.StatusCode.ShouldBe(HttpStatusCode.OK);
            var patched = (await patchResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
            patched.Status.ShouldBe("active");
            patched.ConsecutiveFailures.ShouldBe(0);
            patched.DisabledReason.ShouldBeNull();
        }

        // Advance past backoff of Probe #5 so all 16 pending deliveries are due again.
        timeProvider.Advance(TimeSpan.FromSeconds(1));

        await using (var finalClaimScope = workerHost.Services.CreateAsyncScope())
        {
            var claimer = finalClaimScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var batch1 = await claimer.ClaimBatchAsync("worker-1", 50);
            batch1.Count.ShouldBe(8);
            var batch2 = await claimer.ClaimBatchAsync("worker-1", 50);
            batch2.Count.ShouldBe(8);
        }
    }

    [Fact]
    public async Task CircuitBreaker_NonProbe2xxAndStaleProbeToken_DoNotBypassCooldownOrCorruptNewCycle()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);

        using var apiFactory = CreateApiFactory(timeProvider);
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "CB Race Guard Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("http://127.0.0.1:9999/hook", "Guard EP", ["*"], 8, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        for (var i = 0; i < 4; i++)
        {
            using var evResp = await client.PostAsJsonAsync(
                "/v1/events",
                new { eventType = "cb.race", payload = new { i } });
            evResp.EnsureSuccessStatusCode();
        }

        using var workerHost = BuildWorkerHost(timeProvider, new Dictionary<string, string?>
        {
            ["Circuit:FailureThreshold"] = "1"
        });

        // Claim two items while endpoint is still active.
        ClaimedDelivery item1;
        ClaimedDelivery item2;
        await using (var claimScope = workerHost.Services.CreateAsyncScope())
        {
            var claimer = claimScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var batch = await claimer.ClaimBatchAsync("worker-1", 2);
            batch.Count.ShouldBe(2);
            item1 = batch[0];
            item2 = batch[1];
        }

        // Item 1 fails -> opens circuit (trips=1, openUntil = start + 300s).
        await using (var w1 = workerHost.Services.CreateAsyncScope())
        {
            var writer = w1.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            await writer.WriteResultAsync(
                item1,
                "worker-1",
                new DeliveryAttemptResult(DeliveryOutcomeKind.HttpError, start, 10, 500, null, "err"));
        }

        // Item 2 (pre-outage in-flight, non-probe) arrives late with 200 OK -> must NOT close circuit_open!
        await using (var w2 = workerHost.Services.CreateAsyncScope())
        {
            var writer = w2.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            await writer.WriteResultAsync(
                item2,
                "worker-1",
                new DeliveryAttemptResult(DeliveryOutcomeKind.Success, start, 10, 200, null, "late ok"));
        }

        using (var check1 = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative)))
        {
            var details = (await check1.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
            details.Status.ShouldBe("circuit_open");
            details.CircuitOpenUntil.ShouldBe(start.AddSeconds(300));
        }

        // Advance 300s, claim a probe, then manually reset via PATCH { enabled: true } while probe is in flight,
        // and re-open circuit in a brand new cycle.
        timeProvider.Advance(TimeSpan.FromSeconds(300));
        ClaimedDelivery staleProbe;
        await using (var probeScope = workerHost.Services.CreateAsyncScope())
        {
            var claimer = probeScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            staleProbe = (await claimer.ClaimProbesAsync("worker-1", 10)).ShouldHaveSingleItem();
        }

        using (var resetResp = await client.PatchAsJsonAsync($"/v1/endpoints/{endpoint.Id}", new { enabled = true }))
        {
            resetResp.EnsureSuccessStatusCode();
        }

        // Re-open circuit with remaining delivery.
        ClaimedDelivery newCycleItem;
        await using (var newScope = workerHost.Services.CreateAsyncScope())
        {
            var claimer = newScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            newCycleItem = (await claimer.ClaimBatchAsync("worker-1", 1)).ShouldHaveSingleItem();
        }

        var cycle2OpenTime = timeProvider.GetUtcNow();
        await using (var w3 = workerHost.Services.CreateAsyncScope())
        {
            var writer = w3.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            await writer.WriteResultAsync(
                newCycleItem,
                "worker-1",
                new DeliveryAttemptResult(DeliveryOutcomeKind.HttpError, cycle2OpenTime, 10, 500, null, "err"));
        }

        // Stale probe finishes late with failure -> its ProbeLockedUntil does not match DB's NULL token,
        // so it must NOT escalate trips or extend cooldown!
        await using (var wStale = workerHost.Services.CreateAsyncScope())
        {
            var writer = wStale.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            await writer.WriteResultAsync(
                staleProbe,
                "worker-1",
                new DeliveryAttemptResult(DeliveryOutcomeKind.HttpError, cycle2OpenTime, 20, 500, null, "stale probe fail"));
        }

        using (var check2 = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative)))
        {
            var details = (await check2.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
            details.Status.ShouldBe("circuit_open");
            details.CircuitOpenUntil.ShouldBe(cycle2OpenTime.AddSeconds(300));
        }

        // PATCH { enabled: false } clears circuit_open_until and PATCH { enabled: true } clears consecutive_failures even from active.
        using (var disableResp = await client.PatchAsJsonAsync($"/v1/endpoints/{endpoint.Id}", new { enabled = false }))
        {
            var details = (await disableResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
            details.Status.ShouldBe("disabled");
            details.DisabledReason.ShouldBe("manual");
            details.CircuitOpenUntil.ShouldBeNull();
        }

        using (var enableResp = await client.PatchAsJsonAsync($"/v1/endpoints/{endpoint.Id}", new { enabled = true }))
        {
            var details = (await enableResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
            details.Status.ShouldBe("active");
            details.ConsecutiveFailures.ShouldBe(0);
        }
    }

    [Fact]
    public async Task Http410AndRetryAfter_DisableEndpointOn410AndRespectRetryAfterHeader()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var nextStatus = StatusCodes.Status429TooManyRequests;

        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(ctx =>
        {
            ctx.Response.StatusCode = nextStatus;
            if (nextStatus == StatusCodes.Status429TooManyRequests)
            {
                ctx.Response.Headers.RetryAfter = "45";
            }

            return Task.CompletedTask;
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateApiFactory(timeProvider);
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "410 and Retry-After Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "410 EP", ["*"], 8, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var ev1Resp = await client.PostAsJsonAsync("/v1/events", new { eventType = "test.a", payload = new { a = 1 } });
        var ev1 = (await ev1Resp.Content.ReadFromJsonAsync<IngestEventResponse>())!;
        using var ev2Resp = await client.PostAsJsonAsync("/v1/events", new { eventType = "test.b", payload = new { b = 2 } });
        ev2Resp.EnsureSuccessStatusCode();

        using var workerHost = BuildWorkerHost(timeProvider);

        ClaimedDelivery firstItem;
        await using (var s1 = workerHost.Services.CreateAsyncScope())
        {
            var claimer = s1.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            firstItem = (await claimer.ClaimBatchAsync("worker-1", 1)).ShouldHaveSingleItem();
        }

        await ExecuteAttemptAsync(workerHost, firstItem, "worker-1");

        // 429 with Retry-After: 45 must push nextAttemptAt >= start + 45s.
        using (var delPageResp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ev1.EventId}", UriKind.Relative)))
        {
            var page = (await delPageResp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>())!;
            var d = page.Items.ShouldHaveSingleItem();
            d.Status.ShouldBe("pending");
            d.NextAttemptAt.ShouldBe(start.AddSeconds(45));
        }

        // Now second delivery gets 410 Gone -> endpoint immediately disabled with reason 'gone'.
        nextStatus = StatusCodes.Status410Gone;
        ClaimedDelivery secondItem;
        await using (var s2 = workerHost.Services.CreateAsyncScope())
        {
            var claimer = s2.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            secondItem = (await claimer.ClaimBatchAsync("worker-1", 1)).ShouldHaveSingleItem();
        }

        await ExecuteAttemptAsync(workerHost, secondItem, "worker-1");

        using (var epDetailsResp = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative)))
        {
            var epDetails = (await epDetailsResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
            epDetails.Status.ShouldBe("disabled");
            epDetails.DisabledReason.ShouldBe("gone");
        }
    }

    [Fact]
    public async Task CircuitBreaker_LiveDeliveryDispatcher_OpensHalfOpenProbesAndRecoversQueuedDeliveries()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var shouldFail = true;
        var totalReceiverHits = 0;

        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(ctx =>
        {
            Interlocked.Increment(ref totalReceiverHits);
            ctx.Response.StatusCode = shouldFail
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateApiFactory(timeProvider);
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "CB Live Dispatcher Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Live CB EP", ["*"], 2, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        const int totalEvents = 15;
        for (var i = 0; i < totalEvents; i++)
        {
            using var evResp = await client.PostAsJsonAsync(
                "/v1/events",
                new { eventType = "cb.live", payload = new { i } });
            evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        var logSink = new TestLogSink();
        using var workerHost = BuildWorkerHost(
            timeProvider,
            new Dictionary<string, string?>
            {
                ["Delivery:ClaimBatchSize"] = "2",
                ["Delivery:SenderConcurrency"] = "4",
                ["Delivery:BackoffBaseSeconds"] = "60.0",
                ["Delivery:BackoffCapSeconds"] = "120.0",
                ["Circuit:FailureThreshold"] = "10",
                ["Circuit:CooldownSeconds"] = "300"
            },
            logSink);

        await workerHost.StartAsync();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        var opened = false;
        while (DateTimeOffset.UtcNow < deadline)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(20);

            await using var scope = apiFactory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var epState = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id);
            var inFlight = await db.Deliveries.AsNoTracking()
                .CountAsync(d => d.EndpointId == endpoint.Id && d.Status == DeliveryStatus.InFlight);
            if (epState.Status == EndpointStatus.CircuitOpen && inFlight == 0)
            {
                opened = true;
                break;
            }
        }

        opened.ShouldBeTrue("Live DeliveryDispatcher did not open circuit_open within timeout.");

        // Cooldown is 300s; advancing 150s must NOT trigger any probe or delivery.
        var hitsDuringCooldownStart = Volatile.Read(ref totalReceiverHits);
        timeProvider.Advance(TimeSpan.FromSeconds(150));
        await Task.Delay(150);
        Volatile.Read(ref totalReceiverHits).ShouldBe(hitsDuringCooldownStart);

        // Recover receiver and advance past 300s cooldown -> live half-open probe fires, recovers active, and drains remaining deliveries.
        shouldFail = false;
        timeProvider.Advance(TimeSpan.FromSeconds(151));

        var recovered = false;
        deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(20);

            await using var scope = apiFactory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var succeeded = await db.Deliveries.AsNoTracking()
                .CountAsync(d => d.EndpointId == endpoint.Id && d.Status == DeliveryStatus.Succeeded);
            var epState = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpoint.Id);
            if (succeeded == totalEvents && epState.Status == EndpointStatus.Active)
            {
                recovered = true;
                break;
            }
        }

        await workerHost.StopAsync(CancellationToken.None);

        recovered.ShouldBeTrue("Live DeliveryDispatcher did not recover endpoint and deliver all queued events.");
        logSink.DetailedEntries.ShouldNotContain(e => e.Level >= LogEventLevel.Error);
        logSink.Entries.ShouldContain(e => e.Contains("claimed 1 half-open probes", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CircuitBreaker_MetricCircuitOpened_IncrementsOnlyOnCommittedOpenNotOnLeaseLost()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        long circuitOpenedMetricDelta = 0;

        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "HookRelay" &&
                instrument.Name == "hookrelay.endpoints.circuit_opened")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, measurement, _, _) =>
            Interlocked.Add(ref circuitOpenedMetricDelta, measurement));
        meterListener.Start();

        using var apiFactory = CreateApiFactory(timeProvider);
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Metric Circuit Opened Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("http://127.0.0.1:9999/hook", "Metric EP", ["*"], 8, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using (var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "cb.metric", payload = new { i = 0 } }))
        {
            evResp.EnsureSuccessStatusCode();
        }

        using var workerHost = BuildWorkerHost(timeProvider, new Dictionary<string, string?>
        {
            ["Circuit:FailureThreshold"] = "1"
        });

        ClaimedDelivery staleClaim;
        await using (var sA = workerHost.Services.CreateAsyncScope())
        {
            staleClaim = (await sA.ServiceProvider.GetRequiredService<DeliveryClaimer>()
                .ClaimBatchAsync("w-a", 1)).ShouldHaveSingleItem();
        }

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "UPDATE deliveries SET locked_until = now() - interval '10 seconds' WHERE id = @id;",
                conn);
            cmd.Parameters.AddWithValue("id", staleClaim.DeliveryId);
            await cmd.ExecuteNonQueryAsync();
        }

        ClaimedDelivery winnerClaim;
        await using (var sB = workerHost.Services.CreateAsyncScope())
        {
            winnerClaim = (await sB.ServiceProvider.GetRequiredService<DeliveryClaimer>()
                .ClaimBatchAsync("w-b", 1)).ShouldHaveSingleItem();
        }

        winnerClaim.DeliveryId.ShouldBe(staleClaim.DeliveryId);
        winnerClaim.AttemptCount.ShouldBe(2);

        // Stale LeaseLost attempt must NOT increment circuit_opened metric.
        await using (var staleWriteScope = workerHost.Services.CreateAsyncScope())
        {
            var writer = staleWriteScope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            var status = await writer.WriteResultAsync(
                staleClaim,
                "w-a",
                new DeliveryAttemptResult(DeliveryOutcomeKind.HttpError, start, 10, 500, null, "stale"));
            status.ShouldBe(DeliveryWriteStatus.LeaseLost);
        }

        Interlocked.Read(ref circuitOpenedMetricDelta).ShouldBe(0);

        // Winner commit opens circuit -> metric increments by 1.
        await using (var winWriteScope = workerHost.Services.CreateAsyncScope())
        {
            var writer = winWriteScope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            var status = await writer.WriteResultAsync(
                winnerClaim,
                "w-b",
                new DeliveryAttemptResult(DeliveryOutcomeKind.HttpError, start, 10, 500, null, "open"));
            status.ShouldBe(DeliveryWriteStatus.Recorded);
        }

        Interlocked.Read(ref circuitOpenedMetricDelta).ShouldBe(1);

        // Half-open probe fails -> re-opens circuit and increments metric to 2.
        timeProvider.Advance(TimeSpan.FromSeconds(300));
        ClaimedDelivery probeClaim;
        await using (var probeScope = workerHost.Services.CreateAsyncScope())
        {
            probeClaim = (await probeScope.ServiceProvider.GetRequiredService<DeliveryClaimer>()
                .ClaimProbesAsync("w-b", 1)).ShouldHaveSingleItem();
        }

        await using (var probeWriteScope = workerHost.Services.CreateAsyncScope())
        {
            var writer = probeWriteScope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            var status = await writer.WriteResultAsync(
                probeClaim,
                "w-b",
                new DeliveryAttemptResult(DeliveryOutcomeKind.HttpError, timeProvider.GetUtcNow(), 10, 500, null, "reopen"));
            status.ShouldBe(DeliveryWriteStatus.Recorded);
        }

        Interlocked.Read(ref circuitOpenedMetricDelta).ShouldBe(2);
    }

    [Fact]
    public async Task Explain_ClaimSqlAndProbeClaimSql_ProduceValidPlansWithLockRows()
    {
        var now = DateTimeOffset.UtcNow;

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await using (var claimExplain = new NpgsqlCommand($"EXPLAIN {DeliveryClaimer.ClaimSql}", conn, tx))
        {
            claimExplain.Parameters.Add(new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = 50 });
            claimExplain.Parameters.Add(new NpgsqlParameter("worker_id", NpgsqlDbType.Text) { Value = "explain-w" });
            claimExplain.Parameters.Add(new NpgsqlParameter("lease_seconds", NpgsqlDbType.Double) { Value = 60.0 });
            claimExplain.Parameters.Add(new NpgsqlParameter("max_attempts", NpgsqlDbType.Integer) { Value = 8 });
            claimExplain.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now });
            claimExplain.Parameters.Add(new NpgsqlParameter("in_flight_endpoint_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = Array.Empty<Guid>() });
            claimExplain.Parameters.Add(new NpgsqlParameter("in_flight_counts", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = Array.Empty<int>() });

            var lines = new List<string>();
            await using var reader = await claimExplain.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }

            var plan = string.Join('\n', lines);
            _output.WriteLine("EXPLAIN ClaimSql (Stage 4):\n" + plan);
            plan.ShouldContain("LockRows");

            // Ensure CTE due has Limit -> Nested Loop, with non-locking Sort on the outer branch
            // and Subquery Scan on picked -> Limit -> LockRows on the inner branch (no Sort above LockRows).
            var cteDueStart = lines.FindIndex(l => l.Contains("CTE due", StringComparison.Ordinal));
            cteDueStart.ShouldBeGreaterThanOrEqualTo(0);
            var limitIndex = lines.FindIndex(cteDueStart + 1, l => l.Contains("->  Limit", StringComparison.Ordinal));
            var nestedLoopIndex = lines.FindIndex(limitIndex + 1, l => l.Contains("->  Nested Loop", StringComparison.Ordinal));
            var pickedIndex = lines.FindIndex(nestedLoopIndex + 1, l => l.Contains("->  Subquery Scan on picked", StringComparison.Ordinal));
            var lockRowsIndex = lines.FindIndex(pickedIndex + 1, l => l.Contains("LockRows", StringComparison.Ordinal));
            limitIndex.ShouldBeGreaterThan(cteDueStart);
            nestedLoopIndex.ShouldBe(limitIndex + 1);
            pickedIndex.ShouldBeGreaterThan(nestedLoopIndex);
            lockRowsIndex.ShouldBeGreaterThan(pickedIndex);
            for (var i = pickedIndex + 1; i < lockRowsIndex; i++)
            {
                lines[i].ShouldNotContain("Sort");
            }
        }

        await using (var probeExplain = new NpgsqlCommand($"EXPLAIN {DeliveryClaimer.ProbeClaimSql}", conn, tx))
        {
            probeExplain.Parameters.Add(new NpgsqlParameter("max_probes", NpgsqlDbType.Integer) { Value = 10 });
            probeExplain.Parameters.Add(new NpgsqlParameter("worker_id", NpgsqlDbType.Text) { Value = "explain-w" });
            probeExplain.Parameters.Add(new NpgsqlParameter("lease_seconds", NpgsqlDbType.Double) { Value = 60.0 });
            probeExplain.Parameters.Add(new NpgsqlParameter("max_attempts", NpgsqlDbType.Integer) { Value = 8 });
            probeExplain.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now });

            var lines = new List<string>();
            await using var reader = await probeExplain.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(0));
            }

            var plan = string.Join('\n', lines);
            _output.WriteLine("EXPLAIN ProbeClaimSql (Stage 4):\n" + plan);
            plan.ShouldContain("LockRows");
        }

        await tx.RollbackAsync();
    }
}
