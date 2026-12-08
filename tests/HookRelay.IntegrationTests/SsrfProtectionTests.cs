using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
using HookRelay.Core.Security;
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
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class SsrfProtectionTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;

    public SsrfProtectionTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync()
    {
        _fixture.Factory.LogSink.Clear();
        return _fixture.Factory.ResetDatabaseAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private sealed class SequenceHostResolver(params IReadOnlyList<IPAddress>[] responses) : IHostResolver
    {
        private readonly ConcurrentQueue<IReadOnlyList<IPAddress>> _queue = new(responses);

        public int CallCount => _callCount;
        private int _callCount;

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            if (_queue.TryDequeue(out var result))
            {
                return Task.FromResult(result);
            }

            return Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Loopback]);
        }
    }

    private static async Task<(WebApplication App, int Port, Func<int> HitCount)> StartReceiverAsync()
    {
        var hits = 0;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.MapPost("/webhook", () =>
        {
            Interlocked.Increment(ref hits);
            return Results.Ok();
        });

        await app.StartAsync();
        var address = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();
        var port = new Uri(address).Port;
        return (app, port, () => Volatile.Read(ref hits));
    }

    private IHost BuildWorkerHost(IHostResolver resolver, int maxAttempts = 1)
    {
        var builder = WorkerHost.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = _fixture.ConnectionString,
            ["Delivery:AllowHttp"] = "true",
            ["Delivery:AllowPrivateNetworks"] = "false",
            ["Delivery:MaxAttempts"] = maxAttempts.ToString(CultureInfo.InvariantCulture),
            ["Delivery:BackoffBaseSeconds"] = "0.05",
            ["Delivery:BackoffFactor"] = "1.0",
            ["Delivery:BackoffCapSeconds"] = "1.0",
            ["Delivery:BackoffJitter"] = "0.0",
            ["Worker:ClaimPollIntervalMilliseconds"] = "25",
            ["Worker:DatabaseReadyRetrySeconds"] = "1"
        });
        builder.Services.RemoveAll<IHostResolver>();
        builder.Services.AddSingleton(resolver);
        return builder.Build();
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
    public async Task ConnectCallback_DnsRebindingToPrivateIp_BlocksConnectionAndIncrementsFailures()
    {
        var (receiverApp, port, hitCount) = await StartReceiverAsync();
        await using var receiverScope = receiverApp;

        var resolver = new SequenceHostResolver(
            [IPAddress.Parse("93.184.216.34")],
            [IPAddress.Loopback]);

        using var apiFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Delivery:AllowHttp", "true");
            builder.UseSetting("Delivery:AllowPrivateNetworks", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostResolver>();
                services.AddSingleton<IHostResolver>(resolver);
            });
        });

        using var client = apiFactory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "DNS Rebinding Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest($"http://rebind.example.test:{port}/webhook", "Rebind EP", ["*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "ssrf.test", payload = new { n = 1 } });
        evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var workerHost = BuildWorkerHost(resolver, maxAttempts: 1);
        await workerHost.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "failed";
        }, TimeSpan.FromSeconds(15), "Rebound delivery did not fail as blocked.");

        await workerHost.StopAsync(CancellationToken.None);

        hitCount().ShouldBe(0);
        resolver.CallCount.ShouldBeGreaterThanOrEqualTo(2);
        summary!.LastStatusCode.ShouldBeNull();
        summary.LastError.ShouldNotBeNull();
        summary.LastError.ShouldContain("SSRF policy");

        using var epDetailsResp = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative));
        var epDetails = (await epDetailsResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
        epDetails.ConsecutiveFailures.ShouldBe(1);
    }

    [Fact]
    public async Task ConnectCallback_MixedPublicAndPrivateAddresses_BlocksConnectionBeforeSocketConnect()
    {
        var (receiverApp, port, hitCount) = await StartReceiverAsync();
        await using var receiverScope = receiverApp;

        var resolver = new SequenceHostResolver(
            [IPAddress.Parse("93.184.216.34")],
            [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("169.254.169.254")]);

        using var apiFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Delivery:AllowHttp", "true");
            builder.UseSetting("Delivery:AllowPrivateNetworks", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostResolver>();
                services.AddSingleton<IHostResolver>(resolver);
            });
        });

        using var client = apiFactory.CreateClient();
        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Mixed IP SSRF Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest($"http://mixed.example.test:{port}/webhook", "Mixed EP", ["*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "ssrf.mixed", payload = new { n = 1 } });
        evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var workerHost = BuildWorkerHost(resolver, maxAttempts: 1);
        await workerHost.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "failed";
        }, TimeSpan.FromSeconds(15), "Mixed-IP delivery did not fail as blocked.");

        await workerHost.StopAsync(CancellationToken.None);

        hitCount().ShouldBe(0);
        summary!.LastStatusCode.ShouldBeNull();
        summary.LastError.ShouldNotBeNull();
        summary.LastError.ShouldContain("SSRF policy");
    }
}
