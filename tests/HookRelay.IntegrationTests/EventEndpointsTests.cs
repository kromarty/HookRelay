using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class EventEndpointsTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;

    public EventEndpointsTests(PostgresContainerFixture fixture)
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
    public async Task IngestEvent_FiftyParallelRequestsWithSameIdempotencyKey_CreatesOneEventAndAllReturn2xx()
    {
        using var setupClient = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(setupClient, "Idempotency Tenant");
        setupClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var ep1Resp = await setupClient.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/a", "A", ["order.*"], 8, true));
        ep1Resp.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var ep2Resp = await setupClient.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/b", "B", ["*"], 8, true));
        ep2Resp.StatusCode.ShouldBe(HttpStatusCode.Created);

        const int concurrency = 50;
        const string idempotencyKey = "race-order-123";
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, concurrency).Select(async _ =>
        {
            using var client = _fixture.Factory.CreateClient();
            client.AuthorizeWithBearer(tenant.ApiKey.Secret);

            await startGate.Task;

            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
            {
                Content = new StringContent(
                    """{"eventType":"order.created","payload":{"orderId":123}}""",
                    Encoding.UTF8,
                    "application/json")
            };
            request.Headers.Add("Idempotency-Key", idempotencyKey);

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadFromJsonAsync<IngestEventResponse>();
            var replayedHeader = response.Headers.TryGetValues("Idempotent-Replayed", out var values)
                ? values.FirstOrDefault()
                : null;

            return (response.StatusCode, body, replayedHeader);
        }).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        results.ShouldAllBe(r => r.StatusCode == HttpStatusCode.Accepted || r.StatusCode == HttpStatusCode.OK);
        results.Count(r => r.StatusCode == HttpStatusCode.Accepted).ShouldBe(1);
        results.Count(r => r.StatusCode == HttpStatusCode.OK && r.replayedHeader == "true").ShouldBe(concurrency - 1);

        var eventId = results[0].body!.EventId;
        results.ShouldAllBe(r => r.body != null && r.body.EventId == eventId && r.body.Deliveries == 2);

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var eventsCountCmd = new NpgsqlCommand("SELECT COUNT(*) FROM events;", connection);
        ((long)(await eventsCountCmd.ExecuteScalarAsync())!).ShouldBe(1L);

        await using var deliveriesCountCmd = new NpgsqlCommand("SELECT COUNT(*) FROM deliveries;", connection);
        ((long)(await deliveriesCountCmd.ExecuteScalarAsync())!).ShouldBe(2L);
    }

    [Fact]
    public async Task IngestEvent_FanOutAcrossEndpoints_IncludesActiveAndCircuitOpenAndSkipsDisabledDeletedAndNonMatching()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Fanout Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var epExact = await CreateEndpointAsync(client, "https://example.com/exact", ["order.created"], enabled: true);
        var epPrefix = await CreateEndpointAsync(client, "https://example.com/prefix", ["order.*"], enabled: true);
        var epCircuitOpen = await CreateEndpointAsync(client, "https://example.com/circuit", ["*"], enabled: true);
        var epDisabled = await CreateEndpointAsync(client, "https://example.com/disabled", ["*"], enabled: false);
        var epOtherType = await CreateEndpointAsync(client, "https://example.com/payment", ["payment.*"], enabled: true);
        var epDeleted = await CreateEndpointAsync(client, "https://example.com/deleted", ["*"], enabled: true);

        using (var deleteResp = await client.DeleteAsync(new Uri($"/v1/endpoints/{epDeleted.Id}", UriKind.Relative)))
        {
            deleteResp.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        await using (var connection = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var updateCmd = new NpgsqlCommand(
                "UPDATE endpoints SET status = 'circuit_open' WHERE id = @id;",
                connection);
            updateCmd.Parameters.AddWithValue("id", epCircuitOpen.Id);
            await updateCmd.ExecuteNonQueryAsync();
        }

        using var response = await client.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(
                """{"eventType":"order.created","payload":{"id":42}}""",
                Encoding.UTF8,
                "application/json"));

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<IngestEventResponse>();
        body.ShouldNotBeNull();
        body.Deliveries.ShouldBe(3);

        await using var verifyConn = new NpgsqlConnection(_fixture.ConnectionString);
        await verifyConn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT endpoint_id, status FROM deliveries WHERE event_id = @eventId;",
            verifyConn);
        cmd.Parameters.AddWithValue("eventId", body.EventId);

        var deliveredEndpoints = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            deliveredEndpoints.Add(reader.GetGuid(0));
            reader.GetString(1).ShouldBe("pending");
        }

        deliveredEndpoints.Count.ShouldBe(3);
        deliveredEndpoints.ShouldContain(epExact.Id);
        deliveredEndpoints.ShouldContain(epPrefix.Id);
        deliveredEndpoints.ShouldContain(epCircuitOpen.Id);
        deliveredEndpoints.ShouldNotContain(epDisabled.Id);
        deliveredEndpoints.ShouldNotContain(epOtherType.Id);
        deliveredEndpoints.ShouldNotContain(epDeleted.Id);
    }

    [Fact]
    public async Task IngestEvent_NoMatchingEndpoints_ReturnsAcceptedWithZeroDeliveriesAndPersistsEvent()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "NoMatch Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        await CreateEndpointAsync(client, "https://example.com/payment", ["payment.succeeded"], enabled: true);

        using var response = await client.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(
                """{"eventType":"order.created","payload":{"id":1}}""",
                Encoding.UTF8,
                "application/json"));

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<IngestEventResponse>();
        body.ShouldNotBeNull();
        body.Deliveries.ShouldBe(0);

        using var detailsResp = await client.GetAsync(new Uri($"/v1/events/{body.EventId}", UriKind.Relative));
        detailsResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var details = await detailsResp.Content.ReadFromJsonAsync<EventDetailsResponse>();
        details.ShouldNotBeNull();
        details.Deliveries.Total.ShouldBe(0);
    }

    [Fact]
    public async Task IngestEvent_FailureBetweenEventAndDeliveryInserts_RollsBackEventAndDeliveries()
    {
        using var faultFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<FailOnDeliverySaveInterceptor>();
                services.AddDbContext<HookRelayDbContext>((sp, options) =>
                {
                    options.AddInterceptors(sp.GetRequiredService<FailOnDeliverySaveInterceptor>());
                });
            });
        });

        using var client = faultFactory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Rollback Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        await CreateEndpointAsync(client, "https://example.com/hooks", ["order.*"], enabled: true);

        using var response = await client.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(
                """{"eventType":"order.created","payload":{"id":99}}""",
                Encoding.UTF8,
                "application/json"));

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        var rawBody = await response.Content.ReadAsStringAsync();
        rawBody.ShouldNotContain("Simulated failure", Case.Insensitive);
        rawBody.ShouldNotContain("InvalidOperationException", Case.Insensitive);
        rawBody.ShouldNotContain("FailOnDeliverySaveInterceptor", Case.Insensitive);

        using var doc = JsonDocument.Parse(rawBody);
        doc.RootElement.GetProperty("status").GetInt32().ShouldBe(500);
        doc.RootElement.GetProperty("title").GetString().ShouldBe("Internal Server Error");
        doc.RootElement.GetProperty("type").GetString().ShouldBe("https://tools.ietf.org/html/rfc9110#section-15.6.1");
        doc.RootElement.GetProperty("detail").GetString().ShouldBe("An unexpected error occurred.");

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var eventsCountCmd = new NpgsqlCommand("SELECT COUNT(*) FROM events;", connection);
        ((long)(await eventsCountCmd.ExecuteScalarAsync())!).ShouldBe(0L);

        await using var deliveriesCountCmd = new NpgsqlCommand("SELECT COUNT(*) FROM deliveries;", connection);
        ((long)(await deliveriesCountCmd.ExecuteScalarAsync())!).ShouldBe(0L);
    }

    [Fact]
    public async Task IngestEvent_PayloadExceedsMaxBytes_Returns413PayloadTooLarge()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Size Limit Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        // 270 KB payload exceeds default MaxPayloadBytes (262,144) while staying within envelope buffer
        var largeString = new string('a', 270_000);
        var json = $$$"""{"eventType":"order.created","payload":{"blob":"{{{largeString}}}"}}""";

        using var response = await client.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(json, Encoding.UTF8, "application/json"));

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task IngestEvent_InvalidInput_ReturnsExpectedProblemDetails()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Validation Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var invalidEventResp = await client.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent("""{"eventType":"Order.Created","payload":[1,2]}""", Encoding.UTF8, "application/json"));
        invalidEventResp.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        invalidEventResp.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        using var invalidJsonResp = await client.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent("{not-json", Encoding.UTF8, "application/json"));
        invalidJsonResp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        invalidJsonResp.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        using var wrongMediaResp = await client.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent("hello", Encoding.UTF8, "text/plain"));
        wrongMediaResp.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task IngestEvent_WithTraceparent_PersistsTraceparentInDatabase()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Trace Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        const string traceparent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent(
                """{"eventType":"order.created","payload":{"id":7}}""",
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("traceparent", traceparent);

        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var body = await response.Content.ReadFromJsonAsync<IngestEventResponse>();
        body.ShouldNotBeNull();

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT traceparent FROM events WHERE id = @id;", connection);
        cmd.Parameters.AddWithValue("id", body.EventId);
        var storedTraceparent = await cmd.ExecuteScalarAsync() as string;

        storedTraceparent.ShouldNotBeNullOrWhiteSpace();
        ActivityContext.TryParse(storedTraceparent, null, out var parsedContext).ShouldBeTrue();
        parsedContext.TraceId.ToHexString().ShouldBe("4bf92f3577b34da6a3ce929d0e0e4736");
    }

    [Fact]
    public async Task ListEvents_WithFromAndToFiltersInUtcAndOffset_FiltersCorrectlyWithout500()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Date Filter Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var e1 = await IngestAsync(client, "order.created", """{"seq":1}""");
        var e2 = await IngestAsync(client, "order.created", """{"seq":2}""");
        var e3 = await IngestAsync(client, "order.created", """{"seq":3}""");

        var t1 = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 12, 6, 14, 0, 0, TimeSpan.Zero);

        await using (var connection = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await UpdateEventCreatedAtAsync(connection, e1.EventId, t1);
            await UpdateEventCreatedAtAsync(connection, e2.EventId, t2);
            await UpdateEventCreatedAtAsync(connection, e3.EventId, t3);
        }

        // UTC Z format: [11:00Z, 13:00Z] -> only e2
        using var utcResp = await client.GetAsync(
            new Uri("/v1/events?from=2026-12-06T11:00:00Z&to=2026-12-06T13:00:00Z", UriKind.Relative));
        utcResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var utcPage = await utcResp.Content.ReadFromJsonAsync<PagedResponse<EventSummaryResponse>>();
        utcPage.ShouldNotBeNull();
        utcPage.Items.Select(i => i.Id).ShouldBe([e2.EventId]);

        // Non-zero timezone offset (+03:00): 14:30+03:00 = 11:30Z, 17:30+03:00 = 14:30Z -> e3, e2
        using var offsetResp = await client.GetAsync(
            new Uri("/v1/events?from=2026-12-06T14:30:00%2B03:00&to=2026-12-06T17:30:00%2B03:00", UriKind.Relative));
        offsetResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var offsetPage = await offsetResp.Content.ReadFromJsonAsync<PagedResponse<EventSummaryResponse>>();
        offsetPage.ShouldNotBeNull();
        offsetPage.Items.Select(i => i.Id).ShouldBe([e3.EventId, e2.EventId]);
    }

    [Fact]
    public async Task IngestEvent_ConcurrentWithDeleteEndpoint_NeverLeavesOrphanedPendingDelivery()
    {
        var deliverySaveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDeliverySave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var barrierFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(new BarrierOnDeliverySaveInterceptor(deliverySaveEntered, allowDeliverySave));
                services.AddDbContext<HookRelayDbContext>((sp, options) =>
                {
                    options.AddInterceptors(sp.GetRequiredService<BarrierOnDeliverySaveInterceptor>());
                });
            });
        });

        using var ingestClient = barrierFactory.CreateClient();
        using var deleteClient = barrierFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(ingestClient, "Race Delete Tenant");
        ingestClient.AuthorizeWithBearer(tenant.ApiKey.Secret);
        deleteClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var endpoint = await CreateEndpointAsync(ingestClient, "https://example.com/hooks/race", ["order.*"], enabled: true);

        // Start ingest; it will acquire FOR KEY SHARE on endpoints, then pause right before inserting delivery
        var ingestTask = ingestClient.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(
                """{"eventType":"order.created","payload":{"race":true}}""",
                Encoding.UTF8,
                "application/json"));

        await deliverySaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Start DELETE while ingest holds FOR KEY SHARE on endpoints; DELETE (FOR UPDATE) must block until ingest commits
        var deleteTask = deleteClient.DeleteAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative));

        // Give DELETE a brief moment to reach the row lock, then release ingest to finish inserting delivery & commit
        await Task.Delay(150);
        allowDeliverySave.SetResult();

        using var ingestResp = await ingestTask.WaitAsync(TimeSpan.FromSeconds(10));
        using var deleteResp = await deleteTask.WaitAsync(TimeSpan.FromSeconds(10));

        ingestResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        deleteResp.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var pendingCmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM deliveries WHERE endpoint_id = @endpointId AND status = 'pending';",
            connection);
        pendingCmd.Parameters.AddWithValue("endpointId", endpoint.Id);
        ((long)(await pendingCmd.ExecuteScalarAsync())!).ShouldBe(0L);

        await using var failedCmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM deliveries WHERE endpoint_id = @endpointId AND status = 'failed' AND last_error = 'endpoint_deleted';",
            connection);
        failedCmd.Parameters.AddWithValue("endpointId", endpoint.Id);
        ((long)(await failedCmd.ExecuteScalarAsync())!).ShouldBe(1L);
    }

    [Fact]
    public async Task IngestEvent_ConcurrentWithPatchDisableEndpoint_SerializesOnEndpointLock()
    {
        var deliverySaveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDeliverySave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var barrierFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(new BarrierOnDeliverySaveInterceptor(deliverySaveEntered, allowDeliverySave));
                services.AddDbContext<HookRelayDbContext>((sp, options) =>
                {
                    options.AddInterceptors(sp.GetRequiredService<BarrierOnDeliverySaveInterceptor>());
                });
            });
        });

        using var ingestClient = barrierFactory.CreateClient();
        using var patchClient = barrierFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(ingestClient, "Race Patch Tenant");
        ingestClient.AuthorizeWithBearer(tenant.ApiKey.Secret);
        patchClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var endpoint = await CreateEndpointAsync(ingestClient, "https://example.com/hooks/patch-race", ["order.*"], enabled: true);

        // Hold ingest inside transaction with FOR KEY SHARE on endpoints.
        var ingestTask = ingestClient.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(
                """{"eventType":"order.created","payload":{"patchRace":true}}""",
                Encoding.UTF8,
                "application/json"));

        await deliverySaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // PATCH (FOR UPDATE) must block until ingest commits rather than racing past FOR KEY SHARE.
        var patchTask = patchClient.PatchAsJsonAsync(
            new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative),
            new { enabled = false });

        await Task.Delay(150);
        patchTask.IsCompleted.ShouldBeFalse();

        allowDeliverySave.SetResult();

        using var ingestResp = await ingestTask.WaitAsync(TimeSpan.FromSeconds(10));
        using var patchResp = await patchTask.WaitAsync(TimeSpan.FromSeconds(10));

        ingestResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await ingestResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;
        ingested.Deliveries.ShouldBe(1);
        patchResp.StatusCode.ShouldBe(HttpStatusCode.OK);

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var statusCmd = new NpgsqlCommand(
            "SELECT status FROM endpoints WHERE id = @endpointId;",
            connection);
        statusCmd.Parameters.AddWithValue("endpointId", endpoint.Id);
        ((string)(await statusCmd.ExecuteScalarAsync())!).ShouldBe("disabled");
    }

    [Fact]
    public async Task DeliveryResultWriter_ConcurrentWithIngestEvent_DoesNotBlockOnEndpointLock()
    {
        using var setupClient = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(setupClient, "NonBlocking Lock Tenant");
        setupClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var endpoint = await CreateEndpointAsync(setupClient, "https://example.com/hooks/concurrent", ["order.*"], enabled: true);

        using var initialEventResp = await setupClient.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "order.created", payload = new { seq = 1 } });
        initialEventResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        ClaimedDelivery claimed;
        await using (var claimScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var claimer = claimScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var batch = await claimer.ClaimBatchAsync("lock-test-worker", 1);
            claimed = batch.ShouldHaveSingleItem();
        }

        var deliverySaveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDeliverySave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var barrierFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(new BarrierOnDeliverySaveInterceptor(deliverySaveEntered, allowDeliverySave));
                services.AddDbContext<HookRelayDbContext>((sp, options) =>
                {
                    options.AddInterceptors(sp.GetRequiredService<BarrierOnDeliverySaveInterceptor>());
                });
            });
        });

        using var ingestClient = barrierFactory.CreateClient();
        ingestClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

        // Hold a second ingest holding FOR KEY SHARE on the same endpoint.
        var ingestTask = ingestClient.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(
                """{"eventType":"order.created","payload":{"seq":2}}""",
                Encoding.UTF8,
                "application/json"));

        await deliverySaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            // DeliveryResultWriter uses FOR NO KEY UPDATE, which must proceed without waiting for ingest's FOR KEY SHARE.
            await using var writeScope = _fixture.Factory.Services.CreateAsyncScope();
            var writer = writeScope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            var writeStatus = await writer.WriteResultAsync(
                claimed,
                "lock-test-worker",
                new DeliveryAttemptResult(
                    DeliveryOutcomeKind.Success,
                    DateTimeOffset.UtcNow,
                    12,
                    200,
                    null,
                    "ok"))
                .WaitAsync(TimeSpan.FromSeconds(5));

            writeStatus.ShouldBe(DeliveryWriteStatus.Recorded);
            ingestTask.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            allowDeliverySave.SetResult();
        }

        using var ingestResp = await ingestTask.WaitAsync(TimeSpan.FromSeconds(10));
        ingestResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task ProbeClaim_ConcurrentWithIngestEvent_ClaimsProbeWithoutSkipping()
    {
        using var setupClient = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(setupClient, "Probe Lock Tenant");
        setupClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var endpoint = await CreateEndpointAsync(setupClient, "https://example.com/hooks/probe-lock", ["order.*"], enabled: true);

        using var initialEventResp = await setupClient.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "order.created", payload = new { seq = 1 } });
        initialEventResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        await using (var connection = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var openCmd = new NpgsqlCommand(
                """
                UPDATE endpoints
                SET status = 'circuit_open',
                    circuit_trips = 1,
                    circuit_open_until = now() - interval '1 minute',
                    probe_locked_until = NULL
                WHERE id = @endpointId;
                """,
                connection);
            openCmd.Parameters.AddWithValue("endpointId", endpoint.Id);
            await openCmd.ExecuteNonQueryAsync();
        }

        var deliverySaveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDeliverySave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var barrierFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(new BarrierOnDeliverySaveInterceptor(deliverySaveEntered, allowDeliverySave));
                services.AddDbContext<HookRelayDbContext>((sp, options) =>
                {
                    options.AddInterceptors(sp.GetRequiredService<BarrierOnDeliverySaveInterceptor>());
                });
            });
        });

        using var ingestClient = barrierFactory.CreateClient();
        ingestClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

        // Hold an ingest transaction holding FOR KEY SHARE on the circuit_open endpoint.
        var ingestTask = ingestClient.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(
                """{"eventType":"order.created","payload":{"seq":2}}""",
                Encoding.UTF8,
                "application/json"));

        await deliverySaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            // ProbeClaimSql uses FOR NO KEY UPDATE OF e SKIP LOCKED, which must claim without waiting for FOR KEY SHARE.
            await using var claimScope = _fixture.Factory.Services.CreateAsyncScope();
            var claimer = claimScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var probes = await claimer.ClaimProbesAsync("probe-lock-worker", 1).WaitAsync(TimeSpan.FromSeconds(5));

            var probe = probes.ShouldHaveSingleItem();
            probe.EndpointId.ShouldBe(endpoint.Id);
            probe.ProbeLockedUntil.HasValue.ShouldBeTrue();
            ingestTask.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            allowDeliverySave.SetResult();
        }

        using var ingestResp = await ingestTask.WaitAsync(TimeSpan.FromSeconds(10));
        ingestResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task DeleteEndpoint_ConcurrentWithIngestEvent_IngestWaitsAndCreatesZeroDeliveries()
    {
        var deleteLockHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var barrierFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(new BarrierBeforeEndpointUpdateCommandInterceptor(deleteLockHeld, allowDelete));
                services.AddDbContext<HookRelayDbContext>((sp, options) =>
                {
                    options.AddInterceptors(sp.GetRequiredService<BarrierBeforeEndpointUpdateCommandInterceptor>());
                });
            });
        });

        using var deleteClient = barrierFactory.CreateClient();
        using var ingestClient = barrierFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(deleteClient, "Reverse Delete Race Tenant");
        deleteClient.AuthorizeWithBearer(tenant.ApiKey.Secret);
        ingestClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var endpoint = await CreateEndpointAsync(deleteClient, "https://example.com/hooks/reverse-delete", ["order.*"], enabled: true);

        // Start DELETE first; it acquires FOR UPDATE and pauses before UPDATE endpoints.
        var deleteTask = deleteClient.DeleteAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative));
        await deleteLockHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var ingestTask = ingestClient.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(
                """{"eventType":"order.created","payload":{"reverseDelete":true}}""",
                Encoding.UTF8,
                "application/json"));

        try
        {
            await Task.Delay(150);
            ingestTask.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            allowDelete.SetResult();
        }

        using var deleteResp = await deleteTask.WaitAsync(TimeSpan.FromSeconds(10));
        using var ingestResp = await ingestTask.WaitAsync(TimeSpan.FromSeconds(10));

        deleteResp.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        ingestResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var ingested = (await ingestResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;
        ingested.Deliveries.ShouldBe(0);

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var countCmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM deliveries WHERE endpoint_id = @endpointId;",
            connection);
        countCmd.Parameters.AddWithValue("endpointId", endpoint.Id);
        ((long)(await countCmd.ExecuteScalarAsync())!).ShouldBe(0L);
    }

    [Fact]
    public async Task PatchDisableEndpoint_ConcurrentWithIngestEvent_IngestWaitsAndCreatesZeroDeliveries()
    {
        var patchLockHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var barrierFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(new BarrierBeforeEndpointUpdateCommandInterceptor(patchLockHeld, allowPatch));
                services.AddDbContext<HookRelayDbContext>((sp, options) =>
                {
                    options.AddInterceptors(sp.GetRequiredService<BarrierBeforeEndpointUpdateCommandInterceptor>());
                });
            });
        });

        using var patchClient = barrierFactory.CreateClient();
        using var ingestClient = barrierFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(patchClient, "Reverse Patch Race Tenant");
        patchClient.AuthorizeWithBearer(tenant.ApiKey.Secret);
        ingestClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var endpoint = await CreateEndpointAsync(patchClient, "https://example.com/hooks/reverse-patch", ["order.*"], enabled: true);

        // Start PATCH first; it acquires FOR UPDATE and pauses before UPDATE endpoints.
        var patchTask = patchClient.PatchAsJsonAsync(
            new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative),
            new { enabled = false });
        await patchLockHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var ingestTask = ingestClient.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(
                """{"eventType":"order.created","payload":{"reversePatch":true}}""",
                Encoding.UTF8,
                "application/json"));

        try
        {
            await Task.Delay(150);
            ingestTask.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            allowPatch.SetResult();
        }

        using var patchResp = await patchTask.WaitAsync(TimeSpan.FromSeconds(10));
        using var ingestResp = await ingestTask.WaitAsync(TimeSpan.FromSeconds(10));

        patchResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        ingestResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var ingested = (await ingestResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;
        ingested.Deliveries.ShouldBe(0);

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var countCmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM deliveries WHERE endpoint_id = @endpointId;",
            connection);
        countCmd.Parameters.AddWithValue("endpointId", endpoint.Id);
        ((long)(await countCmd.ExecuteScalarAsync())!).ShouldBe(0L);

        await using var statusCmd = new NpgsqlCommand(
            "SELECT status FROM endpoints WHERE id = @endpointId;",
            connection);
        statusCmd.Parameters.AddWithValue("endpointId", endpoint.Id);
        ((string)(await statusCmd.ExecuteScalarAsync())!).ShouldBe("disabled");
    }

    [Theory]
    [InlineData("""{"eventType":"order.created","payload":{"text":"a\u0000b"}}""")]
    [InlineData("""{"eventType":"order.created","payload":{"bad":"\uD800"}}""")]
    public async Task IngestEvent_PayloadWithNullCharOrUnpairedSurrogate_Returns422Not500(string rawJson)
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Jsonb Safety Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var response = await client.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(rawJson, Encoding.UTF8, "application/json"));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task IngestEvent_ExceedingEnvelopeAndChunkedStreamWithoutContentLength_Returns413PayloadTooLarge()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Chunked Limit Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var oversized = new string('z', 300_000);
        var rawJson = $$$"""{"eventType":"order.created","payload":{"blob":"{{{oversized}}}"}}""";

        // 1. With Content-Length exceeding MaxPayloadBytes + envelope overhead
        using var contentLengthResp = await client.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(rawJson, Encoding.UTF8, "application/json"));
        contentLengthResp.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        contentLengthResp.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        // 2. Streaming without Content-Length (chunked)
        var bytes = Encoding.UTF8.GetBytes(rawJson);
        using var chunkedContent = new PushStreamContent(bytes, "application/json");
        using var chunkedRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = chunkedContent
        };
        chunkedRequest.Headers.TransferEncodingChunked = true;

        using var chunkedResp = await client.SendAsync(chunkedRequest);
        chunkedResp.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        chunkedResp.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task EventEndpoints_UnauthorizedAndInvalidParameters_ReturnExpectedProblemDetails()
    {
        using var anonClient = _fixture.Factory.CreateClient();

        using (var postUnauth = await anonClient.PostAsync(
                   new Uri("/v1/events", UriKind.Relative),
                   new StringContent("""{"eventType":"order.created","payload":{}}""", Encoding.UTF8, "application/json")))
        {
            postUnauth.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        using (var listUnauth = await anonClient.GetAsync(new Uri("/v1/events", UriKind.Relative)))
        {
            listUnauth.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        using (var getUnauth = await anonClient.GetAsync(new Uri($"/v1/events/{Guid.NewGuid()}", UriKind.Relative)))
        {
            getUnauth.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Negative Cases Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        // Empty Idempotency-Key -> 422
        using (var emptyKeyReq = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
               {
                   Content = new StringContent("""{"eventType":"order.created","payload":{}}""", Encoding.UTF8, "application/json")
               })
        {
            emptyKeyReq.Headers.TryAddWithoutValidation("Idempotency-Key", "   ");
            using var resp = await client.SendAsync(emptyKeyReq);
            resp.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        }

        // > 255 chars Idempotency-Key -> 422
        using (var longKeyReq = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
               {
                   Content = new StringContent("""{"eventType":"order.created","payload":{}}""", Encoding.UTF8, "application/json")
               })
        {
            longKeyReq.Headers.Add("Idempotency-Key", new string('k', 256));
            using var resp = await client.SendAsync(longKeyReq);
            resp.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        }

        // Duplicate Idempotency-Key headers -> 400
        using (var dupKeyReq = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
               {
                   Content = new StringContent("""{"eventType":"order.created","payload":{}}""", Encoding.UTF8, "application/json")
               })
        {
            dupKeyReq.Headers.Add("Idempotency-Key", "key-1");
            dupKeyReq.Headers.Add("Idempotency-Key", "key-2");
            using var resp = await client.SendAsync(dupKeyReq);
            resp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        // Invalid query params on GET /v1/events -> 400
        foreach (var badUrl in new[]
                 {
                     "/v1/events?limit=0",
                     "/v1/events?limit=201",
                     "/v1/events?cursor=not-a-valid-cursor",
                     "/v1/events?eventType=",
                     "/v1/events?eventType=Order.Created"
                 })
        {
            using var resp = await client.GetAsync(new Uri(badUrl, UriKind.Relative));
            resp.StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"Expected 400 for {badUrl}");
            resp.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        }
    }

    [Fact]
    public async Task IngestEvent_IdempotentReplayAfterDeliveryReplay_ReturnsOriginalDeliveryCount()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Replay Count Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var endpoint = await CreateEndpointAsync(client, "https://example.com/hooks/replay", ["order.*"], enabled: true);

        const string idempotencyKey = "order-replay-check";
        using var firstReq = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent("""{"eventType":"order.created","payload":{"id":1}}""", Encoding.UTF8, "application/json")
        };
        firstReq.Headers.Add("Idempotency-Key", idempotencyKey);
        using var firstResp = await client.SendAsync(firstReq);
        firstResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var firstBody = await firstResp.Content.ReadFromJsonAsync<IngestEventResponse>();
        firstBody.ShouldNotBeNull();
        firstBody.Deliveries.ShouldBe(1);

        // Simulate a future manual replay row (replay_of IS NOT NULL)
        await using (var connection = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var origCmd = new NpgsqlCommand(
                "SELECT id FROM deliveries WHERE event_id = @eventId LIMIT 1;",
                connection);
            origCmd.Parameters.AddWithValue("eventId", firstBody.EventId);
            var origDeliveryId = (Guid)(await origCmd.ExecuteScalarAsync())!;

            await using var insertReplayCmd = new NpgsqlCommand(
                """
                INSERT INTO deliveries (id, tenant_id, event_id, endpoint_id, status, attempt_count, next_attempt_at, replay_of, created_at)
                VALUES (@id, @tenantId, @eventId, @endpointId, 'pending', 0, now(), @replayOf, now());
                """,
                connection);
            insertReplayCmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
            insertReplayCmd.Parameters.AddWithValue("tenantId", tenant.Id);
            insertReplayCmd.Parameters.AddWithValue("eventId", firstBody.EventId);
            insertReplayCmd.Parameters.AddWithValue("endpointId", endpoint.Id);
            insertReplayCmd.Parameters.AddWithValue("replayOf", origDeliveryId);
            await insertReplayCmd.ExecuteNonQueryAsync();
        }

        using var repeatReq = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent("""{"eventType":"order.created","payload":{"id":1}}""", Encoding.UTF8, "application/json")
        };
        repeatReq.Headers.Add("Idempotency-Key", idempotencyKey);
        using var repeatResp = await client.SendAsync(repeatReq);
        repeatResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        repeatResp.Headers.GetValues("Idempotent-Replayed").ShouldContain("true");

        var repeatBody = await repeatResp.Content.ReadFromJsonAsync<IngestEventResponse>();
        repeatBody.ShouldNotBeNull();
        repeatBody.EventId.ShouldBe(firstBody.EventId);
        repeatBody.Deliveries.ShouldBe(1);
    }

    [Fact]
    public async Task OpenApiDocument_DocumentsEventsEndpointsAndIdempotencyKeyHeader()
    {
        using var client = _fixture.Factory.CreateClient();
        using var resp = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));
        resp.StatusCode.ShouldBe(HttpStatusCode.OK);

        var openApiJson = await resp.Content.ReadAsStringAsync();
        openApiJson.ShouldContain("/v1/events");
        openApiJson.ShouldContain("Idempotency-Key");
    }

    [Fact]
    public async Task ListAndGetEvents_PaginationAndFilters_ReturnOrderedPagesAndDeliverySummary()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Query Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        await CreateEndpointAsync(client, "https://example.com/orders", ["order.*"], enabled: true);

        var e1 = await IngestAsync(client, "order.created", """{"seq":1}""");
        var e2 = await IngestAsync(client, "payment.paid", """{"seq":2}""");
        var e3 = await IngestAsync(client, "order.updated", """{"seq":3}""");
        var e4 = await IngestAsync(client, "order.created", """{"seq":4}""");

        using var page1Resp = await client.GetAsync(new Uri("/v1/events?limit=2", UriKind.Relative));
        page1Resp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var page1 = await page1Resp.Content.ReadFromJsonAsync<PagedResponse<EventSummaryResponse>>();
        page1.ShouldNotBeNull();
        page1.Items.Count.ShouldBe(2);
        page1.Items[0].Id.ShouldBe(e4.EventId);
        page1.Items[1].Id.ShouldBe(e3.EventId);
        page1.NextCursor.ShouldNotBeNullOrWhiteSpace();

        using var page2Resp = await client.GetAsync(new Uri($"/v1/events?limit=2&cursor={page1.NextCursor}", UriKind.Relative));
        page2Resp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var page2 = await page2Resp.Content.ReadFromJsonAsync<PagedResponse<EventSummaryResponse>>();
        page2.ShouldNotBeNull();
        page2.Items.Count.ShouldBe(2);
        page2.Items[0].Id.ShouldBe(e2.EventId);
        page2.Items[1].Id.ShouldBe(e1.EventId);
        page2.NextCursor.ShouldBeNull();

        using var filteredResp = await client.GetAsync(new Uri("/v1/events?eventType=order.created", UriKind.Relative));
        filteredResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var filtered = await filteredResp.Content.ReadFromJsonAsync<PagedResponse<EventSummaryResponse>>();
        filtered.ShouldNotBeNull();
        filtered.Items.Select(i => i.Id).ShouldBe([e4.EventId, e1.EventId]);
        filtered.Items.ShouldAllBe(i => i.DeliveriesCount == 1);

        using var detailsResp = await client.GetAsync(new Uri($"/v1/events/{e4.EventId}", UriKind.Relative));
        detailsResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var details = await detailsResp.Content.ReadFromJsonAsync<EventDetailsResponse>();
        details.ShouldNotBeNull();
        details.EventType.ShouldBe("order.created");
        details.Payload.GetProperty("seq").GetInt32().ShouldBe(4);
        details.Deliveries.Total.ShouldBe(1);
        details.Deliveries.Pending.ShouldBe(1);
        details.Deliveries.InFlight.ShouldBe(0);
        details.Deliveries.Succeeded.ShouldBe(0);
        details.Deliveries.Failed.ShouldBe(0);

        using var badRangeResp = await client.GetAsync(
            new Uri("/v1/events?from=2026-12-07T00:00:00Z&to=2026-12-06T00:00:00Z", UriKind.Relative));
        badRangeResp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static async Task<CreateEndpointResponse> CreateEndpointAsync(
        HttpClient client,
        string url,
        IReadOnlyList<string> eventTypes,
        bool enabled)
    {
        using var resp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(url, "Test endpoint", eventTypes, 8, enabled));
        resp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var created = await resp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        created.ShouldNotBeNull();
        return created;
    }

    private static async Task<IngestEventResponse> IngestAsync(
        HttpClient client,
        string eventType,
        string payloadJson)
    {
        var json = $$$"""{"eventType":"{{{eventType}}}","payload":{{{payloadJson}}}}""";
        using var resp = await client.PostAsync(
            new Uri("/v1/events", UriKind.Relative),
            new StringContent(json, Encoding.UTF8, "application/json"));
        resp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var body = await resp.Content.ReadFromJsonAsync<IngestEventResponse>();
        body.ShouldNotBeNull();
        return body;
    }

    private static async Task UpdateEventCreatedAtAsync(
        NpgsqlConnection connection,
        Guid eventId,
        DateTimeOffset createdAtUtc)
    {
        await using var cmd = new NpgsqlCommand(
            "UPDATE events SET created_at = @createdAt WHERE id = @id;",
            connection);
        cmd.Parameters.AddWithValue("createdAt", createdAtUtc);
        cmd.Parameters.AddWithValue("id", eventId);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class PushStreamContent : HttpContent
    {
        private readonly byte[] _data;

        public PushStreamContent(byte[] data, string mediaType)
        {
            _data = data;
            Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_data, 0, _data.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class BarrierOnDeliverySaveInterceptor : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _entered;
        private readonly TaskCompletionSource _release;

        public BarrierOnDeliverySaveInterceptor(TaskCompletionSource entered, TaskCompletionSource release)
        {
            _entered = entered;
            _release = release;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not null
                && eventData.Context.ChangeTracker.Entries<Delivery>().Any(e => e.State == EntityState.Added))
            {
                _entered.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FailOnDeliverySaveInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not null
                && eventData.Context.ChangeTracker.Entries<Delivery>().Any(e => e.State == EntityState.Added))
            {
                throw new InvalidOperationException("Simulated failure between event and delivery inserts.");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class BarrierBeforeEndpointUpdateCommandInterceptor : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _entered;
        private readonly TaskCompletionSource _release;

        public BarrierBeforeEndpointUpdateCommandInterceptor(TaskCompletionSource entered, TaskCompletionSource release)
        {
            _entered = entered;
            _release = release;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.Transaction is not null
                && command.CommandText.Contains("UPDATE endpoints", StringComparison.OrdinalIgnoreCase))
            {
                _entered.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
