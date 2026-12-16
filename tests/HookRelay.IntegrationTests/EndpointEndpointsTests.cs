using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Verification;
using HookRelay.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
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
using Serilog;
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

    [Fact]
    public async Task CreateEndpoint_WithoutMaxConcurrency_DefaultsToEight()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client);
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/endpoints")
        {
            Content = new StringContent(
                """{"url":"https://example.com/hooks/default","eventTypes":["order.created"]}""",
                Encoding.UTF8,
                "application/json")
        };
        using var createResp = await client.SendAsync(request);

        createResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var created = await createResp.Content.ReadFromJsonAsync<CreateEndpointResponse>();
        created.ShouldNotBeNull();
        created.MaxConcurrency.ShouldBe(8);
        created.Status.ShouldBe("active");

        using var getResp = await client.GetAsync(new Uri($"/v1/endpoints/{created.Id}", UriKind.Relative));
        getResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var fetched = await getResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>();
        fetched.ShouldNotBeNull();
        fetched.MaxConcurrency.ShouldBe(8);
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

    [Fact]
    public async Task RotateSecret_KeepsPreviousSecretValidFor24HoursThenExpiresAndNeverLogsSecrets()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var capturedSignatures = new ConcurrentQueue<(string DeliveryId, string Timestamp, byte[] Body, string Signature)>();

        var recBuilder = WebApplication.CreateBuilder();
        recBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        recBuilder.Logging.ClearProviders();
        var receiverApp = recBuilder.Build();
        receiverApp.MapPost("/hook", async ctx =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            capturedSignatures.Enqueue((
                ctx.Request.Headers[HookRelayHeaders.Id].ToString(),
                ctx.Request.Headers[HookRelayHeaders.Timestamp].ToString(),
                ms.ToArray(),
                ctx.Request.Headers[HookRelayHeaders.Signature].ToString()));
            ctx.Response.StatusCode = StatusCodes.Status200OK;
        });
        await receiverApp.StartAsync();
        await using var receiverScope = receiverApp;

        var webhookUri = new Uri(new Uri(receiverApp.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single()), "/hook");

        using var apiFactory = _fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Delivery:AllowHttp", "true");
            b.UseSetting("Delivery:AllowPrivateNetworks", "true");
            b.ConfigureServices(s =>
            {
                s.RemoveAll<TimeProvider>();
                s.AddSingleton<TimeProvider>(timeProvider);
            });
        });

        using var client = apiFactory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Rotate Secret Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Rotate EP", ["*"], 8, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var rotateResp = await client.PostAsync(
            new Uri($"/v1/endpoints/{endpoint.Id}/rotate-secret", UriKind.Relative),
            null);
        rotateResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var rotated = (await rotateResp.Content.ReadFromJsonAsync<RotateEndpointSecretResponse>())!;
        rotated.Secret.ShouldStartWith("whsec_");
        rotated.Secret.ShouldNotBe(endpoint.Secret);
        rotated.PreviousSecretExpiresAt.ShouldBe(start.AddHours(24));

        var workerLogSink = new TestLogSink();
        var workerBuilder = WorkerHost.CreateBuilder();
        workerBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = _fixture.ConnectionString,
            ["Delivery:AllowHttp"] = "true",
            ["Delivery:AllowPrivateNetworks"] = "true"
        });
        workerBuilder.Services.RemoveAll<TimeProvider>();
        workerBuilder.Services.AddSingleton<TimeProvider>(timeProvider);
        workerBuilder.Services.RemoveAll<ILoggerFactory>();
        workerBuilder.Services.RemoveAll<ILoggerProvider>();
        workerBuilder.Services.AddSerilog(
            (_, loggerConfiguration) => loggerConfiguration
                .MinimumLevel.Debug()
                .Enrich.FromLogContext()
                .WriteTo.Sink(workerLogSink),
            preserveStaticLogger: true);
        using var workerHost = workerBuilder.Build();

        // Within 24h window: dual signature verifies against BOTH old and new secrets.
        using var ev1Resp = await client.PostAsJsonAsync("/v1/events", new { eventType = "secret.within", payload = new { n = 1 } });
        ev1Resp.EnsureSuccessStatusCode();

        await using (var scope1 = workerHost.Services.CreateAsyncScope())
        {
            var claimer = scope1.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var sender = scope1.ServiceProvider.GetRequiredService<WebhookSender>();
            var writer = scope1.ServiceProvider.GetRequiredService<DeliveryResultWriter>();

            var item = (await claimer.ClaimBatchAsync("rot-worker", 10)).ShouldHaveSingleItem();
            var res = await sender.SendAsync(item);
            res.Outcome.ShouldBe(DeliveryOutcomeKind.Success);
            await writer.WriteResultAsync(item, "rot-worker", res);
        }

        capturedSignatures.TryDequeue(out var sig1).ShouldBeTrue();
        sig1.Signature.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(2);
        WebhookVerifier.Verify(rotated.Secret, sig1.DeliveryId, sig1.Timestamp, sig1.Body, sig1.Signature, timeProvider: timeProvider).ShouldBeTrue();
        WebhookVerifier.Verify(endpoint.Secret, sig1.DeliveryId, sig1.Timestamp, sig1.Body, sig1.Signature, timeProvider: timeProvider).ShouldBeTrue();

        // Advance past 24h expiry -> only new secret is included in signatures.
        timeProvider.Advance(TimeSpan.FromHours(24).Add(TimeSpan.FromSeconds(1)));

        using var ev2Resp = await client.PostAsJsonAsync("/v1/events", new { eventType = "secret.expired", payload = new { n = 2 } });
        ev2Resp.EnsureSuccessStatusCode();

        await using (var scope2 = workerHost.Services.CreateAsyncScope())
        {
            var claimer = scope2.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var sender = scope2.ServiceProvider.GetRequiredService<WebhookSender>();
            var writer = scope2.ServiceProvider.GetRequiredService<DeliveryResultWriter>();

            var item = (await claimer.ClaimBatchAsync("rot-worker", 10)).ShouldHaveSingleItem();
            var res = await sender.SendAsync(item);
            res.Outcome.ShouldBe(DeliveryOutcomeKind.Success);
            await writer.WriteResultAsync(item, "rot-worker", res);
        }

        capturedSignatures.TryDequeue(out var sig2).ShouldBeTrue();
        sig2.Signature.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(1);
        WebhookVerifier.Verify(rotated.Secret, sig2.DeliveryId, sig2.Timestamp, sig2.Body, sig2.Signature, timeProvider: timeProvider).ShouldBeTrue();
        WebhookVerifier.Verify(endpoint.Secret, sig2.DeliveryId, sig2.Timestamp, sig2.Body, sig2.Signature, timeProvider: timeProvider).ShouldBeFalse();

        // Ensure neither old nor new secret nor signatures leaked into API or Worker logs.
        foreach (var entry in _fixture.Factory.LogSink.Entries)
        {
            entry.ShouldNotContain(endpoint.Secret);
            entry.ShouldNotContain(rotated.Secret);
            entry.ShouldNotContain("whsec_");
        }

        workerLogSink.Entries.ShouldNotBeEmpty();
        foreach (var entry in workerLogSink.Entries)
        {
            entry.ShouldNotContain(endpoint.Secret);
            entry.ShouldNotContain(rotated.Secret);
            entry.ShouldNotContain("whsec_");
            entry.ShouldNotContain("v1=");
        }
    }

    [Fact]
    public async Task SendTestEvent_ActiveEndpoint_DeliversPingOnlyToTargetEndpointAndChecksDisabledDeleted()
    {
        var targetReceived = new ConcurrentQueue<(string EventType, byte[] Body)>();
        var otherReceivedCount = 0;

        var recBuilder = WebApplication.CreateBuilder();
        recBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        recBuilder.Logging.ClearProviders();
        var receiverApp = recBuilder.Build();
        receiverApp.MapPost("/target", async ctx =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            using var doc = JsonDocument.Parse(ms.ToArray());
            targetReceived.Enqueue((doc.RootElement.GetProperty("type").GetString()!, ms.ToArray()));
            ctx.Response.StatusCode = StatusCodes.Status200OK;
        });
        receiverApp.MapPost("/other", () =>
        {
            Interlocked.Increment(ref otherReceivedCount);
            return Results.Ok();
        });
        await receiverApp.StartAsync();
        await using var receiverScope = receiverApp;

        var baseUri = new Uri(receiverApp.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single());

        using var apiFactory = _fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Delivery:AllowHttp", "true");
            b.UseSetting("Delivery:AllowPrivateNetworks", "true");
        });
        using var client = apiFactory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Ping Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var targetEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(new Uri(baseUri, "/target").ToString(), "Target", ["order.*"], 8, true));
        var targetEp = (await targetEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var otherEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(new Uri(baseUri, "/other").ToString(), "Other Wildcard", ["*"], 8, true));
        otherEpResp.EnsureSuccessStatusCode();

        using var pingResp = await client.PostAsync(new Uri($"/v1/endpoints/{targetEp.Id}/test", UriKind.Relative), null);
        pingResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ping = (await pingResp.Content.ReadFromJsonAsync<SendTestEventResponse>())!;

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
        while (DateTimeOffset.UtcNow < deadline && targetReceived.IsEmpty)
        {
            await Task.Delay(25);
        }

        await workerHost.StopAsync(CancellationToken.None);

        var delivered = targetReceived.ShouldHaveSingleItem();
        delivered.EventType.ShouldBe("hookrelay.ping");
        using (var doc = JsonDocument.Parse(delivered.Body))
        {
            doc.RootElement.GetProperty("id").GetString().ShouldBe(ping.EventId.ToString("D"));
            doc.RootElement.GetProperty("data").GetProperty("ping").GetBoolean().ShouldBeTrue();
        }
        Volatile.Read(ref otherReceivedCount).ShouldBe(0);

        // Disabled -> 403; Deleted -> 404
        using var disableResp = await client.PatchAsJsonAsync($"/v1/endpoints/{targetEp.Id}", new { enabled = false });
        disableResp.EnsureSuccessStatusCode();

        using var pingDisabled = await client.PostAsync(new Uri($"/v1/endpoints/{targetEp.Id}/test", UriKind.Relative), null);
        pingDisabled.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using var deleteResp = await client.DeleteAsync(new Uri($"/v1/endpoints/{targetEp.Id}", UriKind.Relative));
        deleteResp.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var pingDeleted = await client.PostAsync(new Uri($"/v1/endpoints/{targetEp.Id}/test", UriKind.Relative), null);
        pingDeleted.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ReplayFailed_FiltersByPeriodAndStatusAndEnforcesEndpointState()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Bulk Replay Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/bulk", "Bulk EP", ["*"], 8, true));
        var ep = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var t0 = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        Guid failedInRangeId;
        Guid failedOutOfRangeId;

        await using (var scope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var evId = Guid.CreateVersion7(t0);
            db.Events.Add(new WebhookEvent
            {
                Id = evId,
                TenantId = tenant.Id,
                EventType = "bulk.test",
                Payload = """{"ok":true}""",
                CreatedAt = t0
            });

            failedInRangeId = Guid.CreateVersion7(t0.AddMinutes(5));
            failedOutOfRangeId = Guid.CreateVersion7(t0.AddHours(-2));

            db.Deliveries.AddRange(
                new Delivery
                {
                    Id = failedInRangeId,
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = ep.Id,
                    Status = DeliveryStatus.Failed,
                    AttemptCount = 8,
                    CreatedAt = t0.AddMinutes(5),
                    CompletedAt = t0.AddMinutes(6)
                },
                new Delivery
                {
                    Id = failedOutOfRangeId,
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = ep.Id,
                    Status = DeliveryStatus.Failed,
                    AttemptCount = 8,
                    CreatedAt = t0.AddHours(-2),
                    CompletedAt = t0.AddHours(-1)
                },
                new Delivery
                {
                    Id = Guid.CreateVersion7(t0.AddMinutes(6)),
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = ep.Id,
                    Status = DeliveryStatus.Succeeded,
                    AttemptCount = 1,
                    CreatedAt = t0.AddMinutes(6),
                    CompletedAt = t0.AddMinutes(6)
                });
            await db.SaveChangesAsync();
        }

        // Invalid range -> 400
        using var badRangeResp = await client.PostAsJsonAsync(
            $"/v1/endpoints/{ep.Id}/replay-failed",
            new { from = t0.AddMinutes(10), to = t0 });
        badRangeResp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        // Valid range covering only failedInRangeId
        using var replayResp = await client.PostAsJsonAsync(
            $"/v1/endpoints/{ep.Id}/replay-failed",
            new { from = t0, to = t0.AddMinutes(10) });
        replayResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var replayBody = (await replayResp.Content.ReadFromJsonAsync<ReplayFailedResponse>())!;
        replayBody.Replayed.ShouldBe(1);

        await using (var verifyScope = _fixture.Factory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var newReplay = await db.Deliveries.AsNoTracking()
                .SingleAsync(d => d.EndpointId == ep.Id && d.Status == DeliveryStatus.Pending);
            newReplay.ReplayOf.ShouldBe(failedInRangeId);
        }

        // Disabled -> 403; Deleted -> 404
        using var disableResp = await client.PatchAsJsonAsync($"/v1/endpoints/{ep.Id}", new { enabled = false });
        disableResp.EnsureSuccessStatusCode();

        using var disabledReplayResp = await client.PostAsync(
            new Uri($"/v1/endpoints/{ep.Id}/replay-failed", UriKind.Relative),
            null);
        disabledReplayResp.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using var deleteResp = await client.DeleteAsync(new Uri($"/v1/endpoints/{ep.Id}", UriKind.Relative));
        deleteResp.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        using var deletedReplayResp = await client.PostAsync(
            new Uri($"/v1/endpoints/{ep.Id}/replay-failed", UriKind.Relative),
            null);
        deletedReplayResp.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ReplayFailed_NonEmptyChunkedBodyWithoutContentType_Returns415UnsupportedMediaType()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Chunked 415 Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/chunked", "Chunked EP", ["*"], 8, true));
        var ep = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var content = new UnknownLengthRawContent("""{"from":"2026-12-01T00:00:00Z"}""");
        using var response = await client.PostAsync(
            new Uri($"/v1/endpoints/{ep.Id}/replay-failed", UriKind.Relative),
            content);

        response.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task ReplayFailed_OversizedBody_Returns413PayloadTooLarge()
    {
        using var client = _fixture.Factory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Oversized 413 Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/oversized", "Oversized EP", ["*"], 8, true));
        var ep = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var largeJson = $$$"""{"from":"2026-12-01T00:00:00Z","padding":"{{{new string('a', 5000)}}}"}""";

        using var sizedContent = new StringContent(largeJson, Encoding.UTF8, "application/json");
        using var sizedResp = await client.PostAsync(
            new Uri($"/v1/endpoints/{ep.Id}/replay-failed", UriKind.Relative),
            sizedContent);
        sizedResp.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);

        using var streamingContent = new UnknownLengthRawContent(largeJson, "application/json");
        using var streamingResp = await client.PostAsync(
            new Uri($"/v1/endpoints/{ep.Id}/replay-failed", UriKind.Relative),
            streamingContent);
        streamingResp.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task ReplayFailed_ExceedingMaxBulkReplayCount_Returns422AndCreatesNoDeliveries()
    {
        using var limitedFactory = _fixture.Factory.WithWebHostBuilder(b =>
            b.UseSetting("Delivery:MaxBulkReplayCount", "3"));
        using var client = limitedFactory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Bulk Limit 422 Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("https://example.com/bulk-limit", "Limit EP", ["*"], 8, true));
        var ep = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var t0 = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        await using (var scope = limitedFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var evId = Guid.CreateVersion7(t0);
            db.Events.Add(new WebhookEvent
            {
                Id = evId,
                TenantId = tenant.Id,
                EventType = "bulk.cap",
                Payload = "{}",
                CreatedAt = t0
            });

            for (var i = 0; i < 4; i++)
            {
                db.Deliveries.Add(new Delivery
                {
                    Id = Guid.CreateVersion7(t0.AddSeconds(i)),
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = ep.Id,
                    Status = DeliveryStatus.Failed,
                    AttemptCount = 8,
                    CreatedAt = t0.AddSeconds(i),
                    CompletedAt = t0.AddSeconds(i + 1)
                });
            }

            await db.SaveChangesAsync();
        }

        using var replayResp = await client.PostAsync(
            new Uri($"/v1/endpoints/{ep.Id}/replay-failed", UriKind.Relative),
            null);

        replayResp.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        replayResp.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        await using (var verifyScope = limitedFactory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            (await db.Deliveries.CountAsync(d => d.EndpointId == ep.Id && d.Status == DeliveryStatus.Pending)).ShouldBe(0);
        }
    }

    private sealed class UnknownLengthRawContent : HttpContent
    {
        private readonly byte[] _bytes;

        public UnknownLengthRawContent(string text, string? contentType = null)
        {
            _bytes = Encoding.UTF8.GetBytes(text);
            if (contentType is not null)
            {
                Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
