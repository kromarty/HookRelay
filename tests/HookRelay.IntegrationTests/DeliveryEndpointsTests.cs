using System.Net;
using System.Net.Http.Json;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
        details.Attempts.Count.ShouldBe(2);
        details.Attempts[0].AttemptNo.ShouldBe(1);
        details.Attempts[0].StatusCode.ShouldBe(503);
        details.Attempts[0].ResponseSnippet.ShouldBe("Service Unavailable");
        details.Attempts[1].AttemptNo.ShouldBe(2);
        details.Attempts[1].StatusCode.ShouldBe(200);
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
}

