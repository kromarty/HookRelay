using System.Net;
using System.Net.Http.Json;
using System.Text;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
using HookRelay.Core.Security;
using HookRelay.Infrastructure.Persistence;
using HookRelay.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class EndpointEndpointsTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;

    public EndpointEndpointsTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync() => _fixture.Factory.ResetDatabaseAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task CreateEndpoint_ValidInput_ReturnsSecretOnceAndEncryptsSecretInDatabase()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var request = new CreateEndpointRequest(
            Url: "https://example.com/hooks/orders",
            Description: "Order receiver",
            EventTypes: ["order.created", "order.*"],
            MaxConcurrency: 12,
            Enabled: null);

        using var createResp = await client.PostAsJsonAsync("/v1/endpoints", request);

        createResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var created = await createResp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        created.ShouldNotBeNull();
        created.Id.Version.ShouldBe(7);
        created.Url.ShouldBe("https://example.com/hooks/orders");
        created.Description.ShouldBe("Order receiver");
        created.EventTypes.ShouldBe(["order.created", "order.*"]);
        created.Status.ShouldBe("active");
        created.MaxConcurrency.ShouldBe(12);
        created.Secret.ShouldStartWith("whsec_");

        using var getResp = await client.GetAsync(new Uri($"/v1/endpoints/{created.Id}", UriKind.Relative));
        getResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var getRawJson = await getResp.Content.ReadAsStringAsync();
        getRawJson.ShouldNotContain("secret", Case.Insensitive);
        getRawJson.ShouldNotContain(created.Secret);

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT secret_protected, status FROM endpoints WHERE id = @id;",
            connection);
        cmd.Parameters.AddWithValue("id", created.Id);

        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        var storedProtected = reader.GetString(0);
        var storedStatus = reader.GetString(1);

        storedStatus.ShouldBe("active");
        storedProtected.ShouldNotContain("whsec_");
        storedProtected.ShouldNotContain(created.Secret);

        var protector = _fixture.Factory.Services.GetRequiredService<EndpointSecretProtector>();
        protector.Unprotect(storedProtected).ShouldBe(created.Secret);
    }

    [Theory]
    [InlineData("http://example.com/hooks")]
    [InlineData("ftp://example.com/hooks")]
    [InlineData("https://user:pass@example.com/hooks")]
    [InlineData("https://127.0.0.1/hooks")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://[::1]/hooks")]
    [InlineData("https://loopback.internal/hooks")]
    [InlineData("https://private10.internal/hooks")]
    [InlineData("https://private172.internal/hooks")]
    [InlineData("https://private192.internal/hooks")]
    [InlineData("https://metadata.internal/hooks")]
    [InlineData("https://cgnat.internal/hooks")]
    [InlineData("https://ipv6loopback.internal/hooks")]
    [InlineData("https://mixed.internal/hooks")]
    [InlineData("https://unresolvable.invalid/hooks")]
    public async Task CreateEndpoint_UnsafeOrInvalidUrl_ReturnsUnprocessableEntityProblemDetails(string invalidUrl)
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var request = new CreateEndpointRequest(
            Url: invalidUrl,
            Description: null,
            EventTypes: ["*"],
            MaxConcurrency: null,
            Enabled: null);

        using var response = await client.PostAsJsonAsync("/v1/endpoints", request);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>();
        problem.ShouldNotBeNull();
        problem.Errors.ShouldContainKey("url");
    }

    [Fact]
    public async Task CreateEndpoint_EmptyOrInvalidEventTypes_ReturnsUnprocessableEntityProblemDetails()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var emptyResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks", null, [], null, null));

        emptyResp.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var emptyProblem = await emptyResp.Content.ReadFromJsonAsync<HttpValidationProblemDetails>();
        emptyProblem!.Errors.ShouldContainKey("eventTypes");

        using var invalidPatternResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks", null, ["Order.*"], null, null));

        invalidPatternResp.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task UpdateEndpoint_PartialFieldsAndEnabledToggle_UpdatesOnlyProvidedFields()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/v1", "Initial", ["order.created"], 8, true));
        var created = await createResp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        created.ShouldNotBeNull();

        using var patchDisable = new HttpRequestMessage(HttpMethod.Patch, $"/v1/endpoints/{created.Id}")
        {
            Content = new StringContent(
                """{"enabled": false, "maxConcurrency": 4}""",
                Encoding.UTF8,
                "application/json")
        };
        using var disableResp = await client.SendAsync(patchDisable);

        disableResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var disabled = await disableResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>();
        disabled.ShouldNotBeNull();
        disabled.Status.ShouldBe("disabled");
        disabled.DisabledReason.ShouldBe("manual");
        disabled.MaxConcurrency.ShouldBe(4);
        disabled.Description.ShouldBe("Initial");
        disabled.Url.ShouldBe("https://example.com/hooks/v1");

        using var patchEnableAndClearDesc = new HttpRequestMessage(HttpMethod.Patch, $"/v1/endpoints/{created.Id}")
        {
            Content = new StringContent(
                """{"enabled": true, "description": null}""",
                Encoding.UTF8,
                "application/json")
        };
        using var enableResp = await client.SendAsync(patchEnableAndClearDesc);

        enableResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var reenabled = await enableResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>();
        reenabled.ShouldNotBeNull();
        reenabled.Status.ShouldBe("active");
        reenabled.DisabledReason.ShouldBeNull();
        reenabled.Description.ShouldBeNull();
        reenabled.MaxConcurrency.ShouldBe(4);
    }

    [Fact]
    public async Task DeleteEndpoint_WithExistingDeliveries_SoftDeletesEndpointAndMarksUnfinishedDeliveriesFailed()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/orders", "Orders", ["*"], 8, true));
        var endpoint = await createResp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        endpoint.ShouldNotBeNull();

        Guid pendingDeliveryId;
        Guid inFlightDeliveryId;
        Guid succeededDeliveryId;

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var now = DateTimeOffset.UtcNow;

            var webhookEvent = new WebhookEvent
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                EventType = "order.created",
                Payload = """{"orderId":1}""",
                CreatedAt = now
            };

            var pending = new Delivery
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                EventId = webhookEvent.Id,
                EndpointId = endpoint.Id,
                Status = DeliveryStatus.Pending,
                NextAttemptAt = now,
                CreatedAt = now
            };

            var inFlight = new Delivery
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                EventId = webhookEvent.Id,
                EndpointId = endpoint.Id,
                Status = DeliveryStatus.InFlight,
                AttemptCount = 1,
                LockedBy = "worker-1",
                LockedUntil = now.AddMinutes(1),
                CreatedAt = now
            };

            var succeeded = new Delivery
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                EventId = webhookEvent.Id,
                EndpointId = endpoint.Id,
                Status = DeliveryStatus.Succeeded,
                AttemptCount = 1,
                CompletedAt = now,
                CreatedAt = now
            };

            pendingDeliveryId = pending.Id;
            inFlightDeliveryId = inFlight.Id;
            succeededDeliveryId = succeeded.Id;

            db.Events.Add(webhookEvent);
            db.Deliveries.AddRange(pending, inFlight, succeeded);
            await db.SaveChangesAsync();
        }

        using var deleteResp = await client.DeleteAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative));
        deleteResp.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var getAfterDelete = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative));
        getAfterDelete.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var listAfterDelete = await client.GetAsync(new Uri("/v1/endpoints", UriKind.Relative));
        var page = await listAfterDelete.Content.ReadFromJsonAsync<PagedResponse<EndpointSummaryResponse>>();
        page!.Items.ShouldBeEmpty();

        await using (var verifyScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var pendingAfter = await db.Deliveries.FindAsync(pendingDeliveryId);
            var inFlightAfter = await db.Deliveries.FindAsync(inFlightDeliveryId);
            var succeededAfter = await db.Deliveries.FindAsync(succeededDeliveryId);

            pendingAfter!.Status.ShouldBe(DeliveryStatus.Failed);
            pendingAfter.LastError.ShouldBe("endpoint_deleted");
            pendingAfter.CompletedAt.ShouldNotBeNull();

            inFlightAfter!.Status.ShouldBe(DeliveryStatus.Failed);
            inFlightAfter.LastError.ShouldBe("endpoint_deleted");
            inFlightAfter.LockedBy.ShouldBeNull();
            inFlightAfter.LockedUntil.ShouldBeNull();

            succeededAfter!.Status.ShouldBe(DeliveryStatus.Succeeded);
            succeededAfter.LastError.ShouldBeNull();
        }
    }

    [Theory]
    [InlineData("http://example.com/hooks")]
    [InlineData("https://user:pass@example.com/hooks")]
    [InlineData("https://127.0.0.1/hooks")]
    [InlineData("https://private10.internal/hooks")]
    [InlineData("https://metadata.internal/hooks")]
    public async Task UpdateEndpoint_UnsafeOrInvalidUrl_ReturnsUnprocessableEntityProblemDetails(string invalidUrl)
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/v1", "Orders", ["*"], 8, true));
        var created = await createResp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        created.ShouldNotBeNull();

        using var patchRequest = new HttpRequestMessage(HttpMethod.Patch, $"/v1/endpoints/{created.Id}")
        {
            Content = JsonContent.Create(new { url = invalidUrl })
        };
        using var response = await client.SendAsync(patchRequest);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>();
        problem.ShouldNotBeNull();
        problem.Errors.ShouldContainKey("url");
    }

    [Theory]
    [InlineData("""{"eventTypes": []}""")]
    [InlineData("""{"eventTypes": ["Order.*"]}""")]
    public async Task UpdateEndpoint_EmptyOrInvalidEventTypes_ReturnsUnprocessableEntityProblemDetails(string jsonBody)
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/v1", null, ["*"], 8, true));
        var created = await createResp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        created.ShouldNotBeNull();

        using var patchRequest = new HttpRequestMessage(HttpMethod.Patch, $"/v1/endpoints/{created.Id}")
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        using var response = await client.SendAsync(patchRequest);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>();
        problem.ShouldNotBeNull();
        problem.Errors.ShouldContainKey("eventTypes");
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("[]")]
    [InlineData("""{"maxConcurrency": "abc"}""")]
    [InlineData("""{"eventTypes": [123]}""")]
    [InlineData("""{"enabled": "yes"}""")]
    public async Task UpdateEndpoint_MalformedJsonOrInvalidFieldTypes_ReturnsBadRequestProblemDetails(string jsonBody)
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/v1", null, ["*"], 8, true));
        var created = await createResp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        created.ShouldNotBeNull();

        using var patchRequest = new HttpRequestMessage(HttpMethod.Patch, $"/v1/endpoints/{created.Id}")
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        using var response = await client.SendAsync(patchRequest);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task CreateEndpoint_MalformedJson_ReturnsBadRequestProblemDetails()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var content = new StringContent("{ broken", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(new Uri("/v1/endpoints", UriKind.Relative), content);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task CreateEndpoint_UnsupportedContentType_ReturnsUnsupportedMediaTypeProblemDetails()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var content = new StringContent("{}", Encoding.UTF8, "text/plain");
        using var response = await client.PostAsync(new Uri("/v1/endpoints", UriKind.Relative), content);

        response.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.ShouldNotBeNull();
        problem.Status.ShouldBe(415);
        problem.Title.ShouldBe("Unsupported Media Type");
        problem.Type.ShouldBe("https://tools.ietf.org/html/rfc9110#section-15.5.16");
    }

    [Fact]
    public async Task ListEndpoints_WithCursorPagination_IteratesFromNewestToOldest()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var r1 = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/1", "e1", ["*"], 8, true));
        using var r2 = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/2", "e2", ["*"], 8, true));
        using var r3 = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/hooks/3", "e3", ["*"], 8, true));

        var e1 = await r1.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        var e2 = await r2.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        var e3 = await r3.Content.ReadFromJsonAsync<CreateEndpointResponse>();

        using var page1Resp = await client.GetAsync(new Uri("/v1/endpoints?limit=2", UriKind.Relative));
        page1Resp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var page1 = await page1Resp.Content.ReadFromJsonAsync<PagedResponse<EndpointSummaryResponse>>();
        page1.ShouldNotBeNull();
        page1.Items.Select(x => x.Id).ShouldBe([e3!.Id, e2!.Id]);
        page1.NextCursor.ShouldNotBeNullOrWhiteSpace();

        using var page2Resp = await client.GetAsync(
            new Uri($"/v1/endpoints?limit=2&cursor={Uri.EscapeDataString(page1.NextCursor)}", UriKind.Relative));
        page2Resp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var page2 = await page2Resp.Content.ReadFromJsonAsync<PagedResponse<EndpointSummaryResponse>>();
        page2.ShouldNotBeNull();
        page2.Items.Select(x => x.Id).ShouldBe([e1!.Id]);
        page2.NextCursor.ShouldBeNull();
    }

    [Theory]
    [InlineData("/v1/endpoints?limit=0")]
    [InlineData("/v1/endpoints?limit=201")]
    [InlineData("/v1/endpoints?cursor=not-valid!")]
    public async Task ListEndpoints_InvalidLimitOrCursor_ReturnsBadRequestProblemDetails(string url)
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var response = await client.GetAsync(new Uri(url, UriKind.Relative));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task UpdateEndpoint_DeletedConcurrentlyDuringDnsValidation_ReturnsNotFoundAndPreservesDeletedState()
    {
        var resolver = new BarrierHostResolver("barrier.example.com");
        using var customFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostResolver>();
                services.AddSingleton<IHostResolver>(resolver);
            });
        });

        using var client = customFactory.CreateClient();
        using var deleteClient = customFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);
        deleteClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/initial", "Initial", ["*"], 8, false));
        var created = await createResp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        created.ShouldNotBeNull();

        using var patchRequest = new HttpRequestMessage(HttpMethod.Patch, $"/v1/endpoints/{created.Id}")
        {
            Content = new StringContent(
                """{"url": "https://barrier.example.com/hooks", "enabled": true}""",
                Encoding.UTF8,
                "application/json")
        };

        var patchTask = client.SendAsync(patchRequest);
        await resolver.ResolveStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var deleteResp = await deleteClient.DeleteAsync(new Uri($"/v1/endpoints/{created.Id}", UriKind.Relative));
        deleteResp.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        resolver.ReleaseResolve.TrySetResult();

        using var patchResp = await patchTask;
        patchResp.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        patchResp.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT url, status, disabled_reason, deleted_at FROM endpoints WHERE id = @id;",
            connection);
        cmd.Parameters.AddWithValue("id", created.Id);

        await using var reader = await cmd.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        reader.GetString(0).ShouldBe("https://example.com/initial");
        reader.GetString(1).ShouldBe("disabled");
        reader.GetString(2).ShouldBe("deleted");
        reader.IsDBNull(3).ShouldBeFalse();
    }

    private sealed class BarrierHostResolver : IHostResolver
    {
        private readonly string _blockedHost;

        public BarrierHostResolver(string blockedHost)
        {
            _blockedHost = blockedHost;
        }

        public TaskCompletionSource ResolveStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseResolve { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken = default)
        {
            if (string.Equals(host, _blockedHost, StringComparison.OrdinalIgnoreCase))
            {
                ResolveStarted.TrySetResult();
                await ReleaseResolve.Task.WaitAsync(cancellationToken);
            }

            return [IPAddress.Parse("93.184.216.34")];
        }
    }
}
