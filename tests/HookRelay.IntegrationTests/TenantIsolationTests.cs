using System.Net;
using System.Net.Http.Json;
using System.Text;
using HookRelay.Api.Auth;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class TenantIsolationTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;

    public TenantIsolationTests(PostgresContainerFixture fixture)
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
    public async Task ApiKeyEndpoints_ForeignTenantResource_ReturnsNotFoundAndLeavesKeyIntact()
    {
        using var clientA = _fixture.Factory.CreateClient();
        using var clientB = _fixture.Factory.CreateClient();

        var tenantA = await TestApiHelpers.CreateTenantAsync(clientA, "Tenant A");
        var tenantB = await TestApiHelpers.CreateTenantAsync(clientB, "Tenant B");

        clientA.AuthorizeWithBearer(tenantA.ApiKey.Secret);
        clientB.AuthorizeWithBearer(tenantB.ApiKey.Secret);

        using var keyRespA = await clientA.PostAsJsonAsync("/v1/api-keys", new CreateApiKeyRequest("a-secondary"));
        var keyA = await keyRespA.Content.ReadFromJsonAsync<CreateApiKeyResponse>();
        keyA.ShouldNotBeNull();

        using var listB = await clientB.GetAsync(new Uri("/v1/api-keys", UriKind.Relative));
        var pageB = await listB.Content.ReadFromJsonAsync<PagedResponse<ApiKeyItemResponse>>();
        pageB!.Items.ShouldNotContain(k => k.Id == tenantA.ApiKey.Id || k.Id == keyA.Id);

        using var deleteAttempt = await clientB.DeleteAsync(new Uri($"/v1/api-keys/{keyA.Id}", UriKind.Relative));
        deleteAttempt.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        deleteAttempt.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        using var listA = await clientA.GetAsync(new Uri("/v1/api-keys", UriKind.Relative));
        var pageA = await listA.Content.ReadFromJsonAsync<PagedResponse<ApiKeyItemResponse>>();
        pageA!.Items.ShouldContain(k => k.Id == keyA.Id);
    }

    [Fact]
    public async Task WebhookEndpoints_ForeignTenantResource_ReturnsNotFoundOnGetPatchAndDelete()
    {
        using var clientA = _fixture.Factory.CreateClient();
        using var clientB = _fixture.Factory.CreateClient();

        var tenantA = await TestApiHelpers.CreateTenantAsync(clientA, "Tenant A");
        var tenantB = await TestApiHelpers.CreateTenantAsync(clientB, "Tenant B");

        clientA.AuthorizeWithBearer(tenantA.ApiKey.Secret);
        clientB.AuthorizeWithBearer(tenantB.ApiKey.Secret);

        using var createResp = await clientA.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/a", "Tenant A endpoint", ["order.*"], 8, true));
        var endpointA = await createResp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        endpointA.ShouldNotBeNull();

        using var getAttempt = await clientB.GetAsync(new Uri($"/v1/endpoints/{endpointA.Id}", UriKind.Relative));
        getAttempt.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var patchRequest = new HttpRequestMessage(HttpMethod.Patch, $"/v1/endpoints/{endpointA.Id}")
        {
            Content = new StringContent("""{"enabled": false}""", Encoding.UTF8, "application/json")
        };
        using var patchAttempt = await clientB.SendAsync(patchRequest);
        patchAttempt.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var deleteAttempt = await clientB.DeleteAsync(new Uri($"/v1/endpoints/{endpointA.Id}", UriKind.Relative));
        deleteAttempt.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var listB = await clientB.GetAsync(new Uri("/v1/endpoints", UriKind.Relative));
        var pageB = await listB.Content.ReadFromJsonAsync<PagedResponse<EndpointSummaryResponse>>();
        pageB!.Items.ShouldBeEmpty();

        using var verifyA = await clientA.GetAsync(new Uri($"/v1/endpoints/{endpointA.Id}", UriKind.Relative));
        verifyA.StatusCode.ShouldBe(HttpStatusCode.OK);
        var detailsA = await verifyA.Content.ReadFromJsonAsync<EndpointDetailsResponse>();
        detailsA!.Status.ShouldBe("active");
    }

    [Fact]
    public async Task AllStageOneOperations_WhenExecuted_NeverWriteKeysOrSecretsToLogs()
    {
        using var client = _fixture.Factory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Audit Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createKeyResp = await client.PostAsJsonAsync("/v1/api-keys", new CreateApiKeyRequest("audit-key"));
        var extraKey = await createKeyResp.Content.ReadFromJsonAsync<CreateApiKeyResponse>();
        extraKey.ShouldNotBeNull();

        using var createEndpointResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/audit", "Audit", ["*"], 8, true));
        var endpoint = await createEndpointResp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        endpoint.ShouldNotBeNull();

        const string bogusApiKey = "hr_live_bogus_secret_that_must_not_be_logged_999";
        using var badClient = _fixture.Factory.CreateClient();
        badClient.AuthorizeWithBearer(bogusApiKey);
        using var badAuthResp = await badClient.GetAsync(new Uri("/v1/endpoints", UriKind.Relative));
        badAuthResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        const string bogusAdminKey = "bogus-admin-key-must-not-appear-in-logs";
        using var badAdminReq = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants")
        {
            Content = JsonContent.Create(new CreateTenantRequest("X"))
        };
        badAdminReq.Headers.Add(AdminKeyEndpointFilter.HeaderName, bogusAdminKey);
        using var badAdminResp = await badClient.SendAsync(badAdminReq);
        badAdminResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var logs = _fixture.Factory.LogSink.Entries;
        logs.ShouldNotBeEmpty();

        foreach (var entry in logs)
        {
            entry.ShouldNotContain(DatabaseApiFactory.AdminKey);
            entry.ShouldNotContain(bogusAdminKey);
            entry.ShouldNotContain(tenant.ApiKey.Secret);
            entry.ShouldNotContain(extraKey.Secret);
            entry.ShouldNotContain(bogusApiKey);
            entry.ShouldNotContain(endpoint.Secret);
            entry.ShouldNotContain("whsec_");
        }
    }

    [Fact]
    public async Task EventEndpoints_ForeignTenantResource_IsolatesEventsAndIdempotencyKeys()
    {
        using var clientA = _fixture.Factory.CreateClient();
        using var clientB = _fixture.Factory.CreateClient();

        var tenantA = await TestApiHelpers.CreateTenantAsync(clientA, "Tenant A");
        var tenantB = await TestApiHelpers.CreateTenantAsync(clientB, "Tenant B");

        clientA.AuthorizeWithBearer(tenantA.ApiKey.Secret);
        clientB.AuthorizeWithBearer(tenantB.ApiKey.Secret);

        using var epA = await clientA.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/tenant-a", "A all", ["*"], 8, true));
        epA.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var epB = await clientB.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/tenant-b", "B all", ["*"], 8, true));
        epB.StatusCode.ShouldBe(HttpStatusCode.Created);

        const string sharedIdempotencyKey = "shared-key-001";

        using var reqA = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent(
                """{"eventType":"order.created","payload":{"tenant":"A"}}""",
                Encoding.UTF8,
                "application/json")
        };
        reqA.Headers.Add("Idempotency-Key", sharedIdempotencyKey);
        using var respA = await clientA.SendAsync(reqA);
        respA.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var eventA = await respA.Content.ReadFromJsonAsync<IngestEventResponse>();
        eventA.ShouldNotBeNull();
        eventA.Deliveries.ShouldBe(1);

        using var reqB = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent(
                """{"eventType":"order.created","payload":{"tenant":"B"}}""",
                Encoding.UTF8,
                "application/json")
        };
        reqB.Headers.Add("Idempotency-Key", sharedIdempotencyKey);
        using var respB = await clientB.SendAsync(reqB);
        respB.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var eventB = await respB.Content.ReadFromJsonAsync<IngestEventResponse>();
        eventB.ShouldNotBeNull();
        eventB.EventId.ShouldNotBe(eventA.EventId);
        eventB.Deliveries.ShouldBe(1);

        using var getForeign = await clientB.GetAsync(new Uri($"/v1/events/{eventA.EventId}", UriKind.Relative));
        getForeign.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        getForeign.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        using var listB = await clientB.GetAsync(new Uri("/v1/events", UriKind.Relative));
        listB.StatusCode.ShouldBe(HttpStatusCode.OK);
        var pageB = await listB.Content.ReadFromJsonAsync<PagedResponse<EventSummaryResponse>>();
        pageB!.Items.ShouldNotContain(e => e.Id == eventA.EventId);
        pageB.Items.ShouldContain(e => e.Id == eventB.EventId);
    }

    [Fact]
    public async Task DeliveryEndpoints_ForeignTenantResource_ReturnsNotFoundAndFiltersOutForeignDeliveries()
    {
        using var clientA = _fixture.Factory.CreateClient();
        using var clientB = _fixture.Factory.CreateClient();

        var tenantA = await TestApiHelpers.CreateTenantAsync(clientA, "Tenant A");
        var tenantB = await TestApiHelpers.CreateTenantAsync(clientB, "Tenant B");

        clientA.AuthorizeWithBearer(tenantA.ApiKey.Secret);
        clientB.AuthorizeWithBearer(tenantB.ApiKey.Secret);

        using var epA = await clientA.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/a", "A", ["*"], 8, true));
        epA.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var epB = await clientB.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/b", "B", ["*"], 8, true));
        epB.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var evA = await clientA.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "order.created", payload = new { id = 1 } });
        evA.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var eventAResult = await evA.Content.ReadFromJsonAsync<IngestEventResponse>();

        using var evB = await clientB.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "order.created", payload = new { id = 2 } });
        evB.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var eventBResult = await evB.Content.ReadFromJsonAsync<IngestEventResponse>();

        Guid deliveryAId;
        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            deliveryAId = await db.Deliveries
                .Where(d => d.EventId == eventAResult!.EventId)
                .Select(d => d.Id)
                .SingleAsync();
        }

        using var foreignGet = await clientB.GetAsync(new Uri($"/v1/deliveries/{deliveryAId}", UriKind.Relative));
        foreignGet.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        foreignGet.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        using var listB = await clientB.GetAsync(new Uri("/v1/deliveries", UriKind.Relative));
        listB.StatusCode.ShouldBe(HttpStatusCode.OK);
        var pageB = await listB.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
        pageB!.Items.ShouldNotContain(d => d.Id == deliveryAId);
        pageB.Items.ShouldContain(d => d.EventId == eventBResult!.EventId);
    }

    [Fact]
    public async Task StageFourEndpoints_ForeignTenantResource_ReturnsNotFoundWithoutMutatingState()
    {
        using var clientA = _fixture.Factory.CreateClient();
        using var clientB = _fixture.Factory.CreateClient();

        var tenantA = await TestApiHelpers.CreateTenantAsync(clientA, "Tenant A S4");
        var tenantB = await TestApiHelpers.CreateTenantAsync(clientB, "Tenant B S4");

        clientA.AuthorizeWithBearer(tenantA.ApiKey.Secret);
        clientB.AuthorizeWithBearer(tenantB.ApiKey.Secret);

        using var epResp = await clientA.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/a", "A", ["*"], 8, true));
        var endpointA = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var now = DateTimeOffset.UtcNow;
        var eventId = Guid.CreateVersion7(now);
        var deliveryId = Guid.CreateVersion7(now);

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            db.Events.Add(new WebhookEvent
            {
                Id = eventId,
                TenantId = tenantA.Id,
                EventType = "order.failed",
                Payload = """{"id":1}""",
                CreatedAt = now
            });
            db.Deliveries.Add(new Delivery
            {
                Id = deliveryId,
                TenantId = tenantA.Id,
                EventId = eventId,
                EndpointId = endpointA.Id,
                Status = DeliveryStatus.Failed,
                AttemptCount = 8,
                CreatedAt = now,
                CompletedAt = now
            });
            await db.SaveChangesAsync();
        }

        using var replayForeign = await clientB.PostAsync(new Uri($"/v1/deliveries/{deliveryId}/replay", UriKind.Relative), null);
        replayForeign.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var rotateForeign = await clientB.PostAsync(new Uri($"/v1/endpoints/{endpointA.Id}/rotate-secret", UriKind.Relative), null);
        rotateForeign.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var testForeign = await clientB.PostAsync(new Uri($"/v1/endpoints/{endpointA.Id}/test", UriKind.Relative), null);
        testForeign.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var bulkReplayForeign = await clientB.PostAsync(new Uri($"/v1/endpoints/{endpointA.Id}/replay-failed", UriKind.Relative), null);
        bulkReplayForeign.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await using (var verifyScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            (await db.Deliveries.CountAsync(d => d.TenantId == tenantA.Id)).ShouldBe(1);
            var ep = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == endpointA.Id);
            ep.PreviousSecretProtected.ShouldBeNull();
        }
    }
}

