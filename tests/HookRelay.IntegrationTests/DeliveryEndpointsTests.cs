using System.Net;
using System.Net.Http.Json;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class DeliveryEndpointsTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;

    public DeliveryEndpointsTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync()
    {
        _fixture.Factory.LogSink.Clear();
        return _fixture.Factory.ResetDatabaseAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ListDeliveries_WithFiltersAndCursorPagination_ReturnsFilteredOrderedPages()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Deliveries Filter Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var ep1Resp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/ep1", "EP1", ["order.*"], 8, true));
        var ep1 = (await ep1Resp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var ep2Resp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/ep2", "EP2", ["order.*"], 8, true));
        var ep2 = (await ep2Resp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var t0 = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var ev1Id = Guid.CreateVersion7(t0);
        var ev2Id = Guid.CreateVersion7(t0.AddMinutes(5));
        var d1Id = Guid.CreateVersion7(t0);
        var d2Id = Guid.CreateVersion7(t0.AddMinutes(2));
        var d3Id = Guid.CreateVersion7(t0.AddMinutes(5));

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            db.Events.AddRange(
                new WebhookEvent
                {
                    Id = ev1Id,
                    TenantId = tenant.Id,
                    EventType = "order.created",
                    Payload = """{"n":1}""",
                    CreatedAt = t0
                },
                new WebhookEvent
                {
                    Id = ev2Id,
                    TenantId = tenant.Id,
                    EventType = "order.paid",
                    Payload = """{"n":2}""",
                    CreatedAt = t0.AddMinutes(5)
                });

            db.Deliveries.AddRange(
                new Delivery
                {
                    Id = d1Id,
                    TenantId = tenant.Id,
                    EventId = ev1Id,
                    EndpointId = ep1.Id,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    LastStatusCode = 200,
                    CreatedAt = t0,
                    CompletedAt = t0.AddSeconds(1)
                },
                new Delivery
                {
                    Id = d2Id,
                    TenantId = tenant.Id,
                    EventId = ev1Id,
                    EndpointId = ep2.Id,
                    Status = DeliveryStatus.Failed,
                    AttemptCount = 8,
                    LastStatusCode = 500,
                    LastError = "HTTP 500",
                    CreatedAt = t0.AddMinutes(2),
                    CompletedAt = t0.AddMinutes(3)
                },
                new Delivery
                {
                    Id = d3Id,
                    TenantId = tenant.Id,
                    EventId = ev2Id,
                    EndpointId = ep1.Id,
                    Status = DeliveryStatus.Pending,
                    AttemptCount = 0,
                    NextAttemptAt = t0.AddMinutes(5),
                    CreatedAt = t0.AddMinutes(5)
                });

            await db.SaveChangesAsync();
        }

        // Cursor pagination limit=2 across all 3 deliveries
        using var page1Resp = await client.GetAsync(new Uri("/v1/deliveries?limit=2", UriKind.Relative));
        page1Resp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var page1 = (await page1Resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>())!;
        page1.Items.Select(x => x.Id).ShouldBe([d3Id, d2Id]);
        page1.NextCursor.ShouldNotBeNullOrWhiteSpace();

        using var page2Resp = await client.GetAsync(
            new Uri($"/v1/deliveries?limit=2&cursor={Uri.EscapeDataString(page1.NextCursor)}", UriKind.Relative));
        page2Resp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var page2 = (await page2Resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>())!;
        page2.Items.Select(x => x.Id).ShouldBe([d1Id]);
        page2.NextCursor.ShouldBeNull();

        // Filter by endpointId and status
        using var filteredEp1 = await client.GetAsync(
            new Uri($"/v1/deliveries?endpointId={ep1.Id}&status=succeeded", UriKind.Relative));
        filteredEp1.StatusCode.ShouldBe(HttpStatusCode.OK);
        var ep1Page = (await filteredEp1.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>())!;
        ep1Page.Items.Select(x => x.Id).ShouldBe([d1Id]);

        // Filter by eventId
        using var filteredEvent = await client.GetAsync(
            new Uri($"/v1/deliveries?eventId={ev1Id}", UriKind.Relative));
        filteredEvent.StatusCode.ShouldBe(HttpStatusCode.OK);
        var eventPage = (await filteredEvent.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>())!;
        eventPage.Items.Select(x => x.Id).ShouldBe([d2Id, d1Id]);

        // Filter by from/to with non-UTC offset (+03:00) covering only d2
        var fromPlus3 = Uri.EscapeDataString("2026-12-07T13:01:00+03:00");
        var toPlus3 = Uri.EscapeDataString("2026-12-07T13:03:00+03:00");
        using var rangeResp = await client.GetAsync(
            new Uri($"/v1/deliveries?from={fromPlus3}&to={toPlus3}", UriKind.Relative));
        rangeResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var rangePage = (await rangeResp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>())!;
        rangePage.Items.Select(x => x.Id).ShouldBe([d2Id]);
    }

    [Fact]
    public async Task GetDelivery_WithAttempts_ReturnsDetailsAndOrderedAttempts()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Delivery Details Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hook", "Hook", ["order.*"], 8, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var t0 = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var eventId = Guid.CreateVersion7(t0);
        var deliveryId = Guid.CreateVersion7(t0);

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            db.Events.Add(new WebhookEvent
            {
                Id = eventId,
                TenantId = tenant.Id,
                EventType = "order.created",
                Payload = """{"orderId":1}""",
                CreatedAt = t0
            });

            db.Deliveries.Add(new Delivery
            {
                Id = deliveryId,
                TenantId = tenant.Id,
                EventId = eventId,
                EndpointId = endpoint.Id,
                Status = DeliveryStatus.Succeeded,
                AttemptCount = 2,
                LastStatusCode = 200,
                CreatedAt = t0,
                CompletedAt = t0.AddSeconds(6)
            });

            db.DeliveryAttempts.AddRange(
                new DeliveryAttempt
                {
                    Id = Guid.CreateVersion7(t0.AddSeconds(5)),
                    DeliveryId = deliveryId,
                    AttemptNo = 2,
                    StartedAt = t0.AddSeconds(5),
                    DurationMs = 42,
                    StatusCode = 200,
                    Error = null,
                    ResponseSnippet = "ok"
                },
                new DeliveryAttempt
                {
                    Id = Guid.CreateVersion7(t0),
                    DeliveryId = deliveryId,
                    AttemptNo = 1,
                    StartedAt = t0,
                    DurationMs = 310,
                    StatusCode = 503,
                    Error = null,
                    ResponseSnippet = "Service Unavailable"
                });

            await db.SaveChangesAsync();
        }

        using var response = await client.GetAsync(new Uri($"/v1/deliveries/{deliveryId}", UriKind.Relative));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var details = (await response.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;
        details.Id.ShouldBe(deliveryId);
        details.EventId.ShouldBe(eventId);
        details.EndpointId.ShouldBe(endpoint.Id);
        details.Status.ShouldBe("succeeded");
        details.AttemptCount.ShouldBe(2);
        details.LastStatusCode.ShouldBe(200);
        details.CreatedAt.ShouldBe(t0);
        details.CompletedAt.ShouldBe(t0.AddSeconds(6));
        details.Attempts.Count.ShouldBe(2);
        details.Attempts[0].AttemptNo.ShouldBe(1);
        details.Attempts[0].StartedAt.ShouldBe(t0);
        details.Attempts[0].DurationMs.ShouldBe(310);
        details.Attempts[0].StatusCode.ShouldBe(503);
        details.Attempts[0].Error.ShouldBeNull();
        details.Attempts[0].ResponseSnippet.ShouldBe("Service Unavailable");
        details.Attempts[1].AttemptNo.ShouldBe(2);
        details.Attempts[1].StartedAt.ShouldBe(t0.AddSeconds(5));
        details.Attempts[1].DurationMs.ShouldBe(42);
        details.Attempts[1].StatusCode.ShouldBe(200);
        details.Attempts[1].Error.ShouldBeNull();
        details.Attempts[1].ResponseSnippet.ShouldBe("ok");
    }

    [Theory]
    [InlineData("/v1/deliveries?status=unknown")]
    [InlineData("/v1/deliveries?limit=0")]
    [InlineData("/v1/deliveries?limit=201")]
    [InlineData("/v1/deliveries?cursor=not-a-cursor")]
    [InlineData("/v1/deliveries?from=2026-12-08T00:00:00Z&to=2026-12-07T00:00:00Z")]
    public async Task ListDeliveries_InvalidQueryParameters_Returns400ProblemDetails(string url)
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Validation Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var response = await client.GetAsync(new Uri(url, UriKind.Relative));
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task DeliveryEndpoints_Unauthenticated_Returns401()
    {
        using var client = _fixture.Factory.CreateClient();

        using var listResp = await client.GetAsync(new Uri("/v1/deliveries", UriKind.Relative));
        listResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var getResp = await client.GetAsync(new Uri($"/v1/deliveries/{Guid.NewGuid()}", UriKind.Relative));
        getResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetDelivery_MissingId_Returns404ProblemDetails()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Missing Delivery Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var response = await client.GetAsync(new Uri($"/v1/deliveries/{Guid.NewGuid()}", UriKind.Relative));
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Theory]
    [InlineData(DeliveryStatus.Succeeded)]
    [InlineData(DeliveryStatus.Failed)]
    public async Task ReplayDelivery_CompletedDelivery_CreatesPendingReplayAndDelivers(DeliveryStatus initialStatus)
    {
        var receivedDeliveryIds = new List<string>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var receiverApp = builder.Build();
        receiverApp.MapPost("/hook", ctx =>
        {
            receivedDeliveryIds.Add(ctx.Request.Headers["HookRelay-Id"].ToString());
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });
        await receiverApp.StartAsync();
        await using var receiverScope = receiverApp;

        var baseAddress = receiverApp.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();
        var webhookUri = new Uri(new Uri(baseAddress), "/hook");

        using var apiFactory = _fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Delivery:AllowHttp", "true");
            b.UseSetting("Delivery:AllowPrivateNetworks", "true");
        });
        using var client = apiFactory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Replay Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Replay EP", ["*"], 8, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var now = DateTimeOffset.UtcNow;
        var eventId = Guid.CreateVersion7(now);
        var originalId = Guid.CreateVersion7(now);

        await using (var scope = apiFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            db.Events.Add(new WebhookEvent
            {
                Id = eventId,
                TenantId = tenant.Id,
                EventType = "order.replayed",
                Payload = """{"id":42}""",
                CreatedAt = now
            });
            db.Deliveries.Add(new Delivery
            {
                Id = originalId,
                TenantId = tenant.Id,
                EventId = eventId,
                EndpointId = endpoint.Id,
                Status = initialStatus,
                AttemptCount = initialStatus == DeliveryStatus.Failed ? 8 : 1,
                LastStatusCode = initialStatus == DeliveryStatus.Failed ? 500 : 200,
                CreatedAt = now,
                CompletedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var replayResp = await client.PostAsync(new Uri($"/v1/deliveries/{originalId}/replay", UriKind.Relative), null);
        replayResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var replay = (await replayResp.Content.ReadFromJsonAsync<ReplayDeliveryResponse>())!;
        replay.ReplayOf.ShouldBe(originalId);
        replay.DeliveryId.ShouldNotBe(originalId);

        var workerBuilder = WorkerHost.CreateBuilder();
        workerBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = _fixture.ConnectionString,
            ["Delivery:AllowHttp"] = "true",
            ["Delivery:AllowPrivateNetworks"] = "true",
            ["Worker:ClaimPollIntervalMilliseconds"] = "25",
            ["Worker:DatabaseReadyRetrySeconds"] = "1"
        });
        using var workerHost = workerBuilder.Build();
        await workerHost.StartAsync();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        DeliveryDetailsResponse? details = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var dResp = await client.GetAsync(new Uri($"/v1/deliveries/{replay.DeliveryId}", UriKind.Relative));
            details = await dResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>();
            if (details?.Status == "succeeded")
            {
                break;
            }

            await Task.Delay(25);
        }

        await workerHost.StopAsync(CancellationToken.None);

        details.ShouldNotBeNull();
        details.Status.ShouldBe("succeeded");
        details.ReplayOf.ShouldBe(originalId);
        receivedDeliveryIds.ShouldBe([replay.DeliveryId.ToString("D")]);
    }

    [Theory]
    [InlineData(DeliveryStatus.Pending)]
    [InlineData(DeliveryStatus.InFlight)]
    public async Task ReplayDelivery_UncompletedDelivery_Returns409Conflict(DeliveryStatus activeStatus)
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Replay Conflict Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hook", "Hook", ["*"], 8, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var now = DateTimeOffset.UtcNow;
        var eventId = Guid.CreateVersion7(now);
        var deliveryId = Guid.CreateVersion7(now);

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            db.Events.Add(new WebhookEvent
            {
                Id = eventId,
                TenantId = tenant.Id,
                EventType = "order.pending",
                Payload = """{"id":1}""",
                CreatedAt = now
            });
            db.Deliveries.Add(new Delivery
            {
                Id = deliveryId,
                TenantId = tenant.Id,
                EventId = eventId,
                EndpointId = endpoint.Id,
                Status = activeStatus,
                AttemptCount = activeStatus == DeliveryStatus.InFlight ? 1 : 0,
                NextAttemptAt = activeStatus == DeliveryStatus.Pending ? now : null,
                LockedBy = activeStatus == DeliveryStatus.InFlight ? "w1" : null,
                LockedUntil = activeStatus == DeliveryStatus.InFlight ? now.AddSeconds(60) : null,
                CreatedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var response = await client.PostAsync(new Uri($"/v1/deliveries/{deliveryId}/replay", UriKind.Relative), null);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task ReplayDelivery_DisabledOrDeletedEndpoint_Returns403Or404()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Replay Endpoint State Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var disabledEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/disabled", "Disabled", ["*"], 8, false));
        var disabledEp = (await disabledEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var deletedEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/deleted", "Deleted", ["*"], 8, true));
        var deletedEp = (await deletedEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var now = DateTimeOffset.UtcNow;
        var eventId = Guid.CreateVersion7(now);
        var disabledDeliveryId = Guid.CreateVersion7(now);
        var deletedDeliveryId = Guid.CreateVersion7(now);

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            db.Events.Add(new WebhookEvent
            {
                Id = eventId,
                TenantId = tenant.Id,
                EventType = "order.state",
                Payload = """{"id":1}""",
                CreatedAt = now
            });
            db.Deliveries.AddRange(
                new Delivery
                {
                    Id = disabledDeliveryId,
                    TenantId = tenant.Id,
                    EventId = eventId,
                    EndpointId = disabledEp.Id,
                    Status = DeliveryStatus.Failed,
                    AttemptCount = 8,
                    CreatedAt = now,
                    CompletedAt = now
                },
                new Delivery
                {
                    Id = deletedDeliveryId,
                    TenantId = tenant.Id,
                    EventId = eventId,
                    EndpointId = deletedEp.Id,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    CreatedAt = now,
                    CompletedAt = now
                });
            await db.SaveChangesAsync();
        }

        using var delEpResp = await client.DeleteAsync(new Uri($"/v1/endpoints/{deletedEp.Id}", UriKind.Relative));
        delEpResp.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var disabledReplayResp = await client.PostAsync(
            new Uri($"/v1/deliveries/{disabledDeliveryId}/replay", UriKind.Relative),
            null);
        disabledReplayResp.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        disabledReplayResp.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        using var deletedReplayResp = await client.PostAsync(
            new Uri($"/v1/deliveries/{deletedDeliveryId}/replay", UriKind.Relative),
            null);
        deletedReplayResp.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        deletedReplayResp.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task ReplayAndBulkReplay_ConcurrentWithRetentionCleanup_NeverReturn500()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Replay Retention Race Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/race-retention", "Race Retention EP", ["*"], 8, true));
        var ep = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var oldTime = now.AddDays(-35);
        const int count = 40;
        var deliveryIds = new List<Guid>(count);

        await using (var setupScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var events = new List<WebhookEvent>(count);
            var deliveries = new List<Delivery>(count);

            for (var i = 0; i < count; i++)
            {
                var ts = oldTime.AddSeconds(i);
                var evId = Guid.CreateVersion7(ts);
                var delId = Guid.CreateVersion7(ts);
                deliveryIds.Add(delId);
                events.Add(new WebhookEvent
                {
                    Id = evId,
                    TenantId = tenant.Id,
                    EventType = "race.ret",
                    Payload = "{}",
                    CreatedAt = ts
                });
                deliveries.Add(new Delivery
                {
                    Id = delId,
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = ep.Id,
                    Status = DeliveryStatus.Failed,
                    AttemptCount = 8,
                    CreatedAt = ts,
                    CompletedAt = ts.AddSeconds(1)
                });
            }

            db.Events.AddRange(events);
            db.Deliveries.AddRange(deliveries);
            await db.SaveChangesAsync();
        }

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var retentionTask = Task.Run(async () =>
        {
            await using var retScope = _fixture.Factory.Services.CreateAsyncScope();
            var db = retScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var cleanup = new RetentionCleanupService(
                db,
                Options.Create(new Core.Options.RetentionOptions { Days = 30, BatchSize = 5, IntervalMinutes = 60 }),
                new FakeTimeProvider(now),
                NullLogger<RetentionCleanupService>.Instance);
            await barrier.Task;
            await cleanup.CleanupAsync();
        });

        var singleReplayTasks = deliveryIds.Select(id => Task.Run(async () =>
        {
            using var replayClient = _fixture.Factory.CreateClient();
            replayClient.AuthorizeWithBearer(tenant.ApiKey.Secret);
            await barrier.Task;
            using var resp = await replayClient.PostAsync(
                new Uri($"/v1/deliveries/{id}/replay", UriKind.Relative),
                null);
            return resp.StatusCode;
        })).ToArray();

        var bulkReplayTask = Task.Run(async () =>
        {
            using var bulkClient = _fixture.Factory.CreateClient();
            bulkClient.AuthorizeWithBearer(tenant.ApiKey.Secret);
            await barrier.Task;
            using var resp = await bulkClient.PostAsync(
                new Uri($"/v1/endpoints/{ep.Id}/replay-failed", UriKind.Relative),
                null);
            return resp.StatusCode;
        });

        barrier.SetResult();
        await retentionTask;
        var singleStatuses = await Task.WhenAll(singleReplayTasks);
        var bulkStatus = await bulkReplayTask;

        singleStatuses.ShouldAllBe(s => s == HttpStatusCode.Accepted || s == HttpStatusCode.NotFound);
        bulkStatus.ShouldBe(HttpStatusCode.Accepted);
    }
}

