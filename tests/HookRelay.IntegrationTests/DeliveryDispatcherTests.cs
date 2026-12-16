using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Infrastructure.Observability;
using HookRelay.Infrastructure.Persistence;
using HookRelay.SampleReceiver;
using HookRelay.Verification;
using HookRelay.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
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
public sealed class DeliveryDispatcherTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private readonly ITestOutputHelper _output;

    public DeliveryDispatcherTests(PostgresContainerFixture fixture, ITestOutputHelper output)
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

    private WebApplicationFactory<Program> CreateLocalDeliveryApiFactory() =>
        _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Delivery:AllowHttp", "true");
            builder.UseSetting("Delivery:AllowPrivateNetworks", "true");
        });

    private IHost BuildWorkerHost(
        IDictionary<string, string?>? overrides = null,
        TestLogSink? logSink = null,
        Action<IHostApplicationBuilder>? configureBuilder = null)
    {
        var builder = WorkerHost.CreateBuilder();
        var config = new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = _fixture.ConnectionString,
            ["Delivery:AllowHttp"] = "true",
            ["Delivery:AllowPrivateNetworks"] = "true",
            ["Worker:ClaimPollIntervalMilliseconds"] = "25",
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

        configureBuilder?.Invoke(builder);
        return builder.Build();
    }

    private sealed record CapturedWebhook(
        string? DeliveryId,
        string? EventId,
        string? Timestamp,
        string? Attempt,
        string? Signature,
        string? UserAgent,
        string? Traceparent,
        byte[] RawBody,
        DateTimeOffset ReceivedAt);

    private static async Task<(WebApplication App, Uri WebhookUri)> StartHttpReceiverAsync(
        Func<HttpContext, CapturedWebhook, Task> handler)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.MapPost("/webhook", async context =>
        {
            using var ms = new MemoryStream();
            await context.Request.Body.CopyToAsync(ms, context.RequestAborted);

            var captured = new CapturedWebhook(
                context.Request.Headers[HookRelayHeaders.Id].FirstOrDefault(),
                context.Request.Headers[HookRelayHeaders.EventId].FirstOrDefault(),
                context.Request.Headers[HookRelayHeaders.Timestamp].FirstOrDefault(),
                context.Request.Headers[HookRelayHeaders.Attempt].FirstOrDefault(),
                context.Request.Headers[HookRelayHeaders.Signature].FirstOrDefault(),
                context.Request.Headers.UserAgent.ToString(),
                context.Request.Headers["traceparent"].FirstOrDefault(),
                ms.ToArray(),
                DateTimeOffset.UtcNow);

            await handler(context, captured);
        });

        await app.StartAsync();

        var baseUrl = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();

        return (app, new Uri(new Uri(baseUrl), "/webhook"));
    }

    private static async Task WaitUntilAsync(
        Func<Task<bool>> predicate,
        TimeSpan timeout,
        string failureMessage)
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
    public async Task Dispatch_FirstAttemptSucceeds_DeliversSignedWebhookAndUpdatesJournal()
    {
        var received = new ConcurrentQueue<CapturedWebhook>();
        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(async (ctx, captured) =>
        {
            received.Enqueue(captured);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"ok":true}""", ctx.RequestAborted);
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Stage3 Happy Path");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Local Receiver", ["order.*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        const string traceparent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
        using var eventReq = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent(
                """{"eventType":"order.created","payload":{"orderId":777}}""",
                Encoding.UTF8,
                "application/json")
        };
        eventReq.Headers.Add("traceparent", traceparent);
        using var eventResp = await client.SendAsync(eventReq);
        eventResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await eventResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;
        ingested.Deliveries.ShouldBe(1);

        var workerLogSink = new TestLogSink();
        using var workerHost = BuildWorkerHost(logSink: workerLogSink);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await workerHost.StartAsync(cts.Token);

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "succeeded";
        }, TimeSpan.FromSeconds(15), "Delivery did not transition to succeeded.");

        await workerHost.StopAsync(CancellationToken.None);

        received.Count.ShouldBe(1);
        var webhook = received.Single();
        webhook.DeliveryId.ShouldBe(summary!.Id.ToString("D"));
        webhook.EventId.ShouldBe(ingested.EventId.ToString("D"));
        webhook.Attempt.ShouldBe("1");
        webhook.UserAgent.ShouldBe(HookRelayHeaders.UserAgent);
        webhook.Traceparent.ShouldNotBeNullOrWhiteSpace();
        ActivityContext.TryParse(webhook.Traceparent, null, out var parsedContext).ShouldBeTrue();
        parsedContext.TraceId.ToString().ShouldBe("4bf92f3577b34da6a3ce929d0e0e4736");

        workerLogSink.Entries.ShouldNotBeEmpty();
        foreach (var entry in workerLogSink.Entries)
        {
            entry.ShouldNotContain(endpoint.Secret);
            entry.ShouldNotContain("whsec_");
            entry.ShouldNotContain(webhook.Signature!);
            entry.ShouldNotContain("v1=");
            entry.ShouldNotContain("\"orderId\":777");
        }

        WebhookVerifier.Verify(
            endpoint.Secret,
            webhook.DeliveryId,
            webhook.Timestamp,
            webhook.RawBody,
            webhook.Signature).ShouldBeTrue();

        using (var envelope = JsonDocument.Parse(webhook.RawBody))
        {
            envelope.RootElement.GetProperty("id").GetString().ShouldBe(ingested.EventId.ToString("D"));
            envelope.RootElement.GetProperty("type").GetString().ShouldBe("order.created");
            envelope.RootElement.GetProperty("data").GetProperty("orderId").GetInt32().ShouldBe(777);
        }

        using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{summary.Id}", UriKind.Relative));
        detailsResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;
        details.AttemptCount.ShouldBe(1);
        details.LastStatusCode.ShouldBe(200);
        details.LastError.ShouldBeNull();
        details.CompletedAt.ShouldNotBeNull();
        details.Attempts.Count.ShouldBe(1);
        details.Attempts[0].AttemptNo.ShouldBe(1);
        details.Attempts[0].StatusCode.ShouldBe(200);
        details.Attempts[0].ResponseSnippet.ShouldBe("""{"ok":true}""");
    }

    [Fact]
    public async Task Dispatch_FiveHundredTwiceThenTwoHundred_RetriesWithBackoffAndSucceeds()
    {
        var attemptCounter = 0;
        var capturedAttempts = new ConcurrentQueue<CapturedWebhook>();
        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(async (ctx, captured) =>
        {
            capturedAttempts.Enqueue(captured);
            var current = Interlocked.Increment(ref attemptCounter);
            if (current <= 2)
            {
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await ctx.Response.WriteAsync($"fail-{current}", ctx.RequestAborted);
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("recovered", ctx.RequestAborted);
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Retry Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Retry EP", ["*"], 8, true));
        epResp.EnsureSuccessStatusCode();
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "order.updated", payload = new { step = 1 } });
        evResp.EnsureSuccessStatusCode();
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:BackoffBaseSeconds"] = "0.2",
            ["Delivery:BackoffFactor"] = "2.0",
            ["Delivery:BackoffCapSeconds"] = "10.0",
            ["Delivery:BackoffJitter"] = "0.0",
            ["Delivery:MaxAttempts"] = "5"
        });

        await workerHost.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "succeeded";
        }, TimeSpan.FromSeconds(15), "Delivery did not succeed after retries.");

        await workerHost.StopAsync(CancellationToken.None);

        using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{summary!.Id}", UriKind.Relative));
        var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;

        details.AttemptCount.ShouldBe(3);
        details.Attempts.Select(a => a.AttemptNo).ShouldBe([1, 2, 3]);
        details.Attempts.Select(a => a.StatusCode).ShouldBe([500, 500, 200]);
        details.Attempts.Select(a => a.ResponseSnippet).ShouldBe(["fail-1", "fail-2", "recovered"]);

        var delay1 = details.Attempts[1].StartedAt - details.Attempts[0].StartedAt;
        var delay2 = details.Attempts[2].StartedAt - details.Attempts[1].StartedAt;
        delay1.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(180));
        delay2.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(360));

        using var epDetailsResp = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative));
        var epDetails = (await epDetailsResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
        epDetails.ConsecutiveFailures.ShouldBe(0);

        var attempts = capturedAttempts.ToArray();
        attempts.Length.ShouldBe(3);
        attempts.ShouldAllBe(w => w.DeliveryId == summary.Id.ToString("D"));
        attempts.ShouldAllBe(w => w.EventId == ingested.EventId.ToString("D"));
        attempts.ShouldAllBe(w => w.UserAgent == HookRelayHeaders.UserAgent);
        attempts.Select(w => w.Attempt).ShouldBe(["1", "2", "3"]);

        var timestamps = new long[3];
        for (var i = 0; i < attempts.Length; i++)
        {
            WebhookVerifier.Verify(
                endpoint.Secret,
                attempts[i].DeliveryId,
                attempts[i].Timestamp,
                attempts[i].RawBody,
                attempts[i].Signature,
                TimeSpan.FromMinutes(5)).ShouldBeTrue();
            long.TryParse(attempts[i].Timestamp, CultureInfo.InvariantCulture, out timestamps[i]).ShouldBeTrue();
        }

        timestamps[0].ShouldBeLessThanOrEqualTo(timestamps[1]);
        timestamps[1].ShouldBeLessThanOrEqualTo(timestamps[2]);
    }

    [Fact]
    public async Task Dispatch_Persistent500_MovesDeliveryToFailedAfterMaxAttempts()
    {
        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(async (ctx, _) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await ctx.Response.WriteAsync("always failing", ctx.RequestAborted);
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Dead Letter Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Failing EP", ["*"], 8, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "order.failed", payload = new { id = 99 } });
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:BackoffBaseSeconds"] = "0.05",
            ["Delivery:BackoffFactor"] = "1.0",
            ["Delivery:BackoffCapSeconds"] = "1.0",
            ["Delivery:BackoffJitter"] = "0.0",
            ["Delivery:MaxAttempts"] = "3"
        });

        await workerHost.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "failed";
        }, TimeSpan.FromSeconds(15), "Delivery did not move to failed after MaxAttempts.");

        await workerHost.StopAsync(CancellationToken.None);

        summary!.AttemptCount.ShouldBe(3);
        summary.NextAttemptAt.ShouldBeNull();
        summary.CompletedAt.ShouldNotBeNull();
        summary.LastStatusCode.ShouldBe(500);
        summary.LastError.ShouldBe("HTTP 500");

        using var epDetailsResp = await client.GetAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative));
        var epDetails = (await epDetailsResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
        epDetails.ConsecutiveFailures.ShouldBe(3);
    }

    [Fact]
    public async Task Dispatch_ReceiverTimesOut_CountsAsFailureAndTransitionsToFailed()
    {
        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(async (ctx, _) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
                ctx.Response.StatusCode = StatusCodes.Status200OK;
            }
            catch (OperationCanceledException)
            {
                // Expected when sender aborts on timeout.
            }
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Timeout Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Slow EP", ["*"], 8, true));
        epResp.EnsureSuccessStatusCode();

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "order.slow", payload = new { id = 1 } });
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:RequestTimeoutSeconds"] = "1",
            ["Delivery:LeaseSeconds"] = "5",
            ["Delivery:BackoffBaseSeconds"] = "0.05",
            ["Delivery:BackoffFactor"] = "1.0",
            ["Delivery:BackoffCapSeconds"] = "1.0",
            ["Delivery:BackoffJitter"] = "0.0",
            ["Delivery:MaxAttempts"] = "2"
        });

        await workerHost.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "failed";
        }, TimeSpan.FromSeconds(15), "Delivery did not move to failed after timeouts.");

        await workerHost.StopAsync(CancellationToken.None);

        using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{summary!.Id}", UriKind.Relative));
        var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;

        details.AttemptCount.ShouldBe(2);
        details.LastStatusCode.ShouldBeNull();
        details.LastError.ShouldBe("Request timed out.");
        details.Attempts.Count.ShouldBe(2);
        details.Attempts.ShouldAllBe(a => a.StatusCode == null && a.Error == "Request timed out.");
    }

    [Fact]
    public async Task Dispatch_TwoWorkersAnd1000Deliveries_ProcessesEachDeliveryExactlyOnce()
    {
        var receivedIds = new ConcurrentQueue<string>();
        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(async (ctx, captured) =>
        {
            receivedIds.Enqueue(captured.DeliveryId!);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Two Workers Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "High Volume EP", ["*"], 32, true));
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        const int totalDeliveries = 1000;
        var workerOverrides = new Dictionary<string, string?>
        {
            ["Delivery:ClaimBatchSize"] = "50",
            ["Delivery:SenderConcurrency"] = "16",
            ["Worker:ClaimPollIntervalMilliseconds"] = "20"
        };

        var logSink1 = new TestLogSink();
        var logSink2 = new TestLogSink();
        using var workerHost1 = BuildWorkerHost(workerOverrides, logSink1);
        using var workerHost2 = BuildWorkerHost(workerOverrides, logSink2);

        await workerHost1.StartAsync();
        await workerHost2.StartAsync();

        await WaitUntilAsync(() => Task.FromResult(
            logSink1.Entries.Any(e => e.Contains("Delivery dispatcher", StringComparison.Ordinal)) &&
            logSink2.Entries.Any(e => e.Contains("Delivery dispatcher", StringComparison.Ordinal))),
            TimeSpan.FromSeconds(10),
            "Workers did not finish startup before batch insertion.");

        var now = DateTimeOffset.UtcNow;

        await using (var scope = apiFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var events = new List<WebhookEvent>(totalDeliveries);
            var deliveries = new List<Delivery>(totalDeliveries);

            for (var i = 0; i < totalDeliveries; i++)
            {
                var evId = Guid.CreateVersion7(now);
                events.Add(new WebhookEvent
                {
                    Id = evId,
                    TenantId = tenant.Id,
                    EventType = "load.item",
                    Payload = $$$"""{"seq":{{{i}}}}""",
                    CreatedAt = now
                });

                deliveries.Add(new Delivery
                {
                    Id = Guid.CreateVersion7(now),
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Pending,
                    AttemptCount = 0,
                    NextAttemptAt = now,
                    CreatedAt = now
                });
            }

            db.Events.AddRange(events);
            db.Deliveries.AddRange(deliveries);
            await db.SaveChangesAsync();
        }

        try
        {
            await WaitUntilAsync(async () =>
            {
                await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand(
                    "SELECT COUNT(*) FROM deliveries WHERE status = 'succeeded';",
                    conn);
                var count = (long)(await cmd.ExecuteScalarAsync())!;
                return count == totalDeliveries;
            }, TimeSpan.FromSeconds(45), "Not all 1000 deliveries succeeded within timeout.");
        }
        catch (TimeoutException)
        {
            await using var diagConn = new NpgsqlConnection(_fixture.ConnectionString);
            await diagConn.OpenAsync();
            await using var diagCmd = new NpgsqlCommand(
                "SELECT status, COUNT(*) FROM deliveries GROUP BY status;",
                diagConn);
            await using var r = await diagCmd.ExecuteReaderAsync();
            var breakdown = new List<string>();
            while (await r.ReadAsync())
            {
                breakdown.Add($"{r.GetString(0)}={r.GetInt64(1)}");
            }

            var errs1 = string.Join(" | ", logSink1.DetailedEntries.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.Message).Take(3));
            var errs2 = string.Join(" | ", logSink2.DetailedEntries.Where(e => e.Level >= LogEventLevel.Warning).Select(e => e.Message).Take(3));
            throw new TimeoutException($"Timeout waiting for 1000 deliveries. Breakdown=[{string.Join(", ", breakdown)}], received={receivedIds.Count}, w1Warn=[{errs1}], w2Warn=[{errs2}]");
        }

        await workerHost1.StopAsync(CancellationToken.None);
        await workerHost2.StopAsync(CancellationToken.None);

        logSink1.DetailedEntries.ShouldNotContain(e => e.Level >= LogEventLevel.Error);
        logSink2.DetailedEntries.ShouldNotContain(e => e.Level >= LogEventLevel.Error);
        logSink1.Entries.ShouldContain(e => e.Contains("claimed", StringComparison.Ordinal));
        logSink2.Entries.ShouldContain(e => e.Contains("claimed", StringComparison.Ordinal));

        receivedIds.Count.ShouldBe(totalDeliveries);
        receivedIds.Distinct().Count().ShouldBe(totalDeliveries);

        await using var verifyConn = new NpgsqlConnection(_fixture.ConnectionString);
        await verifyConn.OpenAsync();

        await using (var attemptsCmd = new NpgsqlCommand("SELECT COUNT(*) FROM delivery_attempts;", verifyConn))
        {
            ((long)(await attemptsCmd.ExecuteScalarAsync())!).ShouldBe(totalDeliveries);
        }

        await using (var badAttemptCountCmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM deliveries WHERE attempt_count <> 1 OR status <> 'succeeded';",
            verifyConn))
        {
            ((long)(await badAttemptCountCmd.ExecuteScalarAsync())!).ShouldBe(0L);
        }
    }

    [Fact]
    public async Task Dispatch_TwoWorkersAnd40Endpoints400Deliveries_BothWorkersProcessWithoutStarvation()
    {
        var receivedIds = new ConcurrentQueue<string>();
        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(async (ctx, captured) =>
        {
            receivedIds.Enqueue(captured.DeliveryId!);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Multi-Endpoint Two Workers Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        const int endpointCount = 40;
        const int deliveriesPerEndpoint = 10;
        const int totalDeliveries = endpointCount * deliveriesPerEndpoint;

        var now = DateTimeOffset.UtcNow;
        await using (var scope = apiFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var events = new List<WebhookEvent>(totalDeliveries);
            var deliveries = new List<Delivery>(totalDeliveries);

            for (var e = 0; e < endpointCount; e++)
            {
                using var epResp = await client.PostAsJsonAsync(
                    "/v1/endpoints",
                    new CreateEndpointRequest(webhookUri.ToString(), $"EP-{e}", ["*"], 8, true));
                epResp.EnsureSuccessStatusCode();
                var created = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

                for (var i = 0; i < deliveriesPerEndpoint; i++)
                {
                    var evId = Guid.CreateVersion7(now);
                    events.Add(new WebhookEvent
                    {
                        Id = evId,
                        TenantId = tenant.Id,
                        EventType = "multi.item",
                        Payload = $$$"""{"ep":{{{e}}},"seq":{{{i}}}}""",
                        CreatedAt = now
                    });

                    deliveries.Add(new Delivery
                    {
                        Id = Guid.CreateVersion7(now),
                        TenantId = tenant.Id,
                        EventId = evId,
                        EndpointId = created.Id,
                        Status = DeliveryStatus.Pending,
                        AttemptCount = 0,
                        NextAttemptAt = now,
                        CreatedAt = now
                    });
                }
            }

            db.Events.AddRange(events);
            db.Deliveries.AddRange(deliveries);
            await db.SaveChangesAsync();
        }

        var workerOverrides = new Dictionary<string, string?>
        {
            ["Delivery:ClaimBatchSize"] = "20",
            ["Delivery:SenderConcurrency"] = "8",
            ["Worker:ClaimPollIntervalMilliseconds"] = "20"
        };

        var logSink1 = new TestLogSink();
        var logSink2 = new TestLogSink();
        using var workerHost1 = BuildWorkerHost(workerOverrides, logSink1);
        using var workerHost2 = BuildWorkerHost(workerOverrides, logSink2);

        await workerHost1.StartAsync();
        await workerHost2.StartAsync();

        await WaitUntilAsync(async () =>
        {
            await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM deliveries WHERE status = 'succeeded';",
                conn);
            return (long)(await cmd.ExecuteScalarAsync())! == totalDeliveries;
        }, TimeSpan.FromSeconds(45), "Not all 400 deliveries across 40 endpoints succeeded within timeout.");

        await workerHost1.StopAsync(CancellationToken.None);
        await workerHost2.StopAsync(CancellationToken.None);

        logSink1.DetailedEntries.ShouldNotContain(e => e.Level >= LogEventLevel.Error);
        logSink2.DetailedEntries.ShouldNotContain(e => e.Level >= LogEventLevel.Error);
        logSink1.Entries.ShouldContain(e => e.Contains("claimed", StringComparison.Ordinal));
        logSink2.Entries.ShouldContain(e => e.Contains("claimed", StringComparison.Ordinal));

        receivedIds.Count.ShouldBe(totalDeliveries);
        receivedIds.Distinct().Count().ShouldBe(totalDeliveries);

        await using var verifyConn = new NpgsqlConnection(_fixture.ConnectionString);
        await verifyConn.OpenAsync();
        await using var badCmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM deliveries WHERE attempt_count <> 1 OR status <> 'succeeded';",
            verifyConn);
        ((long)(await badCmd.ExecuteScalarAsync())!).ShouldBe(0L);
    }

    [Fact]
    public async Task WriteResultAsync_WhenLeaseLost_DoesNotOverwriteOtherWorkersResult()
    {
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Lease Loss Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("http://127.0.0.1:9999/hook", "Lease EP", ["*"], 8, true));
        epResp.EnsureSuccessStatusCode();

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "lease.test", payload = new { n = 1 } });
        evResp.EnsureSuccessStatusCode();

        using var workerHost = BuildWorkerHost();

        ClaimedDelivery claimedByA;
        await using (var scopeA = workerHost.Services.CreateAsyncScope())
        {
            var claimerA = scopeA.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var batchA = await claimerA.ClaimBatchAsync("worker-a", 10);
            claimedByA = batchA.ShouldHaveSingleItem();
            claimedByA.AttemptCount.ShouldBe(1);
        }

        // Simulate worker-a hanging past lease expiration.
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var expireCmd = new NpgsqlCommand(
                "UPDATE deliveries SET locked_until = now() - interval '10 seconds' WHERE id = @id;",
                conn);
            expireCmd.Parameters.AddWithValue("id", claimedByA.DeliveryId);
            await expireCmd.ExecuteNonQueryAsync();
        }

        ClaimedDelivery claimedByB;
        await using (var scopeB = workerHost.Services.CreateAsyncScope())
        {
            var claimerB = scopeB.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var batchB = await claimerB.ClaimBatchAsync("worker-b", 10);
            claimedByB = batchB.ShouldHaveSingleItem();
            claimedByB.DeliveryId.ShouldBe(claimedByA.DeliveryId);
            claimedByB.AttemptCount.ShouldBe(2);

            var writerB = scopeB.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            var statusB = await writerB.WriteResultAsync(
                claimedByB,
                "worker-b",
                new DeliveryAttemptResult(
                    DeliveryOutcomeKind.Success,
                    DateTimeOffset.UtcNow,
                    25,
                    200,
                    null,
                    "ok"));
            statusB.ShouldBe(DeliveryWriteStatus.Recorded);
        }

        // Stale worker-a wakes up and tries to write a failure result.
        await using (var scopeAWrite = workerHost.Services.CreateAsyncScope())
        {
            var writerA = scopeAWrite.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            var statusA = await writerA.WriteResultAsync(
                claimedByA,
                "worker-a",
                new DeliveryAttemptResult(
                    DeliveryOutcomeKind.HttpError,
                    DateTimeOffset.UtcNow,
                    500,
                    500,
                    null,
                    "stale error"));
            statusA.ShouldBe(DeliveryWriteStatus.LeaseLost);
        }

        using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{claimedByA.DeliveryId}", UriKind.Relative));
        detailsResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;
        details.Status.ShouldBe("succeeded");
        details.AttemptCount.ShouldBe(2);
        details.LastStatusCode.ShouldBe(200);
        details.LastError.ShouldBeNull();
        details.Attempts.Count.ShouldBe(1);
        details.Attempts[0].AttemptNo.ShouldBe(2);
        details.Attempts[0].StatusCode.ShouldBe(200);
    }

    [Fact]
    public async Task ClaimBatchAsync_SkipsNonActiveOrFutureDueAndProducesValidExplainPlan()
    {
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Claim Filter Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var activeEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("http://127.0.0.1:9999/active", "Active", ["*"], 8, true));
        var activeEp = (await activeEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var circuitEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("http://127.0.0.1:9999/circuit", "Circuit", ["*"], 8, true));
        var circuitEp = (await circuitEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var disabledEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("http://127.0.0.1:9999/disabled", "Disabled", ["*"], 8, false));
        var disabledEp = (await disabledEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var deletedEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("http://127.0.0.1:9999/deleted", "Deleted", ["*"], 8, true));
        var deletedEp = (await deletedEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        var now = DateTimeOffset.UtcNow;
        var evId = Guid.CreateVersion7(now);
        var dueActiveId = Guid.CreateVersion7(now);

        await using (var scope = apiFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            await db.Endpoints
                .Where(e => e.Id == circuitEp.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, EndpointStatus.CircuitOpen));
            await db.Endpoints
                .Where(e => e.Id == deletedEp.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.DeletedAt, now));

            db.Events.Add(new WebhookEvent
            {
                Id = evId,
                TenantId = tenant.Id,
                EventType = "filter.test",
                Payload = """{"ok":true}""",
                CreatedAt = now
            });

            db.Deliveries.AddRange(
                new Delivery
                {
                    Id = dueActiveId,
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = activeEp.Id,
                    Status = DeliveryStatus.Pending,
                    NextAttemptAt = now.AddSeconds(-1),
                    CreatedAt = now
                },
                new Delivery
                {
                    Id = Guid.CreateVersion7(now),
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = activeEp.Id,
                    Status = DeliveryStatus.Pending,
                    NextAttemptAt = now.AddMinutes(5),
                    CreatedAt = now
                },
                new Delivery
                {
                    Id = Guid.CreateVersion7(now),
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = circuitEp.Id,
                    Status = DeliveryStatus.Pending,
                    NextAttemptAt = now.AddSeconds(-1),
                    CreatedAt = now
                },
                new Delivery
                {
                    Id = Guid.CreateVersion7(now),
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = disabledEp.Id,
                    Status = DeliveryStatus.Pending,
                    NextAttemptAt = now.AddSeconds(-1),
                    CreatedAt = now
                },
                new Delivery
                {
                    Id = Guid.CreateVersion7(now),
                    TenantId = tenant.Id,
                    EventId = evId,
                    EndpointId = deletedEp.Id,
                    Status = DeliveryStatus.Pending,
                    NextAttemptAt = now.AddSeconds(-1),
                    CreatedAt = now
                });

            await db.SaveChangesAsync();
        }

        // Verify EXPLAIN on PostgreSQL 17 without modifying data (inside rolled-back transaction)
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using var explainCmd = new NpgsqlCommand($"EXPLAIN {DeliveryClaimer.ClaimSql}", conn, tx);
            explainCmd.Parameters.Add(new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = 50 });
            explainCmd.Parameters.Add(new NpgsqlParameter("worker_id", NpgsqlDbType.Text) { Value = "explain-worker" });
            explainCmd.Parameters.Add(new NpgsqlParameter("lease_seconds", NpgsqlDbType.Double) { Value = 60.0 });
            explainCmd.Parameters.Add(new NpgsqlParameter("max_attempts", NpgsqlDbType.Integer) { Value = 8 });
            explainCmd.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now });
            explainCmd.Parameters.Add(new NpgsqlParameter("in_flight_endpoint_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = Array.Empty<Guid>() });
            explainCmd.Parameters.Add(new NpgsqlParameter("in_flight_counts", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = Array.Empty<int>() });

            var planLines = new List<string>();
            await using (var reader = await explainCmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    planLines.Add(reader.GetString(0));
                }
            }

            planLines.ShouldNotBeEmpty();
            var planText = string.Join('\n', planLines);
            _output.WriteLine("EXPLAIN ClaimSql:\n" + planText);
            planText.ShouldContain("LockRows");
            await tx.RollbackAsync();
        }

        using var workerHost = BuildWorkerHost();
        await using var workerScope = workerHost.Services.CreateAsyncScope();
        var claimer = workerScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();

        var claimed = await claimer.ClaimBatchAsync("filter-worker", 50);
        claimed.Count.ShouldBe(1);
        claimed[0].DeliveryId.ShouldBe(dueActiveId);
    }

    private sealed class PoisonedEndpointDelegatingHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.Contains("poison", StringComparison.Ordinal) == true)
            {
                throw new InvalidOperationException("Simulated unexpected sender failure");
            }

            return base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task Dispatch_UnexpectedExceptionInSendAsync_RecordsInternalErrorAndMovesToFailedWithoutBlockingHealthyDelivery()
    {
        var (receiverApp, baseWebhookUri) = await StartHttpReceiverAsync(async (ctx, _) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("healthy", ctx.RequestAborted);
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "FR-E7 Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        var poisonUri = new Uri(baseWebhookUri.GetLeftPart(UriPartial.Authority) + "/poison");
        using var poisonEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(poisonUri.ToString(), "Poison EP", ["poison.*"], 8, true));
        poisonEpResp.EnsureSuccessStatusCode();

        using var healthyEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(baseWebhookUri.ToString(), "Healthy EP", ["healthy.*"], 8, true));
        healthyEpResp.EnsureSuccessStatusCode();

        using var poisonEvResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "poison.boom", payload = new { n = 1 } });
        var poisonEvent = (await poisonEvResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var healthyEvResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "healthy.ok", payload = new { n = 2 } });
        var healthyEvent = (await healthyEvResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        var recordedActivities = new ConcurrentQueue<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HookRelayTelemetry.ActivitySourceName,
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "deliver")
                {
                    recordedActivities.Enqueue(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(activityListener);

        using var workerHost = BuildWorkerHost(
            new Dictionary<string, string?>
            {
                ["Delivery:BackoffBaseSeconds"] = "0.05",
                ["Delivery:BackoffFactor"] = "1.0",
                ["Delivery:BackoffCapSeconds"] = "1.0",
                ["Delivery:BackoffJitter"] = "0.0",
                ["Delivery:MaxAttempts"] = "2"
            },
            configureBuilder: builder =>
            {
                builder.Services
                    .AddHttpClient(WebhookSender.HttpClientName)
                    .AddHttpMessageHandler(() => new PoisonedEndpointDelegatingHandler());
            });

        await workerHost.StartAsync();

        DeliverySummaryResponse? poisonSummary = null;
        DeliverySummaryResponse? healthySummary = null;

        await WaitUntilAsync(async () =>
        {
            using var pResp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={poisonEvent.EventId}", UriKind.Relative));
            var pPage = await pResp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            poisonSummary = pPage?.Items.SingleOrDefault();

            using var hResp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={healthyEvent.EventId}", UriKind.Relative));
            var hPage = await hResp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            healthySummary = hPage?.Items.SingleOrDefault();

            return poisonSummary?.Status == "failed" && healthySummary?.Status == "succeeded";
        }, TimeSpan.FromSeconds(15), "Poisoned delivery did not fail after MaxAttempts or healthy delivery did not succeed.");

        await workerHost.StopAsync(CancellationToken.None);

        var internalErrorActivities = recordedActivities
            .Where(a => Equals(a.GetTagItem("hookrelay.delivery.outcome"), "internal_error"))
            .ToArray();
        internalErrorActivities.Length.ShouldBeGreaterThanOrEqualTo(2);
        internalErrorActivities.ShouldAllBe(a => a.Status == ActivityStatusCode.Error);

        using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{poisonSummary!.Id}", UriKind.Relative));
        var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;
        details.AttemptCount.ShouldBe(2);
        details.LastStatusCode.ShouldBeNull();
        details.LastError.ShouldBe("Simulated unexpected sender failure");
        details.Attempts.Count.ShouldBe(2);
        details.Attempts.ShouldAllBe(a => a.StatusCode == null && a.Error == "Simulated unexpected sender failure");
    }

    [Fact]
    public async Task WriteResultAsync_SameWorkerReclaimsExpiredLease_StaleAttemptReturnsLeaseLostWithoutClearingActiveLease()
    {
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Same Worker Fencing Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("http://127.0.0.1:9999/hook", "Fencing EP", ["*"], 8, true));
        epResp.EnsureSuccessStatusCode();

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "fencing.test", payload = new { n = 1 } });
        evResp.EnsureSuccessStatusCode();

        using var workerHost = BuildWorkerHost();

        ClaimedDelivery attempt1;
        await using (var scope1 = workerHost.Services.CreateAsyncScope())
        {
            var claimer = scope1.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            attempt1 = (await claimer.ClaimBatchAsync("worker-a", 10)).ShouldHaveSingleItem();
            attempt1.AttemptCount.ShouldBe(1);
        }

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var expireCmd = new NpgsqlCommand(
                "UPDATE deliveries SET locked_until = now() - interval '10 seconds' WHERE id = @id;",
                conn);
            expireCmd.Parameters.AddWithValue("id", attempt1.DeliveryId);
            await expireCmd.ExecuteNonQueryAsync();
        }

        ClaimedDelivery attempt2;
        await using (var scope2 = workerHost.Services.CreateAsyncScope())
        {
            var claimer = scope2.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            attempt2 = (await claimer.ClaimBatchAsync("worker-a", 10)).ShouldHaveSingleItem();
            attempt2.DeliveryId.ShouldBe(attempt1.DeliveryId);
            attempt2.AttemptCount.ShouldBe(2);
        }

        // Stale attempt #1 on the same worker-a finishes late and must NOT clear attempt #2's active lease.
        await using (var staleWriteScope = workerHost.Services.CreateAsyncScope())
        {
            var writer = staleWriteScope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            var staleStatus = await writer.WriteResultAsync(
                attempt1,
                "worker-a",
                new DeliveryAttemptResult(
                    DeliveryOutcomeKind.HttpError,
                    DateTimeOffset.UtcNow,
                    65_000,
                    500,
                    null,
                    "stale attempt 1"));
            staleStatus.ShouldBe(DeliveryWriteStatus.LeaseLost);
        }

        await using (var checkScope = apiFactory.Services.CreateAsyncScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            var row = await db.Deliveries.AsNoTracking().SingleAsync(d => d.Id == attempt1.DeliveryId);
            row.Status.ShouldBe(DeliveryStatus.InFlight);
            row.LockedBy.ShouldBe("worker-a");
            row.AttemptCount.ShouldBe(2);
            (await db.DeliveryAttempts.CountAsync(a => a.DeliveryId == attempt1.DeliveryId)).ShouldBe(0);
        }

        // Now active attempt #2 writes its result cleanly.
        await using (var activeWriteScope = workerHost.Services.CreateAsyncScope())
        {
            var writer = activeWriteScope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            var activeStatus = await writer.WriteResultAsync(
                attempt2,
                "worker-a",
                new DeliveryAttemptResult(
                    DeliveryOutcomeKind.Success,
                    DateTimeOffset.UtcNow,
                    15,
                    200,
                    null,
                    "ok"));
            activeStatus.ShouldBe(DeliveryWriteStatus.Recorded);
        }

        using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{attempt1.DeliveryId}", UriKind.Relative));
        var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;
        details.Status.ShouldBe("succeeded");
        details.AttemptCount.ShouldBe(2);
        details.Attempts.ShouldHaveSingleItem().AttemptNo.ShouldBe(2);
    }

    [Fact]
    public async Task WriteResultAsync_ConcurrentWithDeleteEndpoint_NeverDeadlocksWith40P01()
    {
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Deadlock Race Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var workerHost = BuildWorkerHost();

        for (var iteration = 0; iteration < 10; iteration++)
        {
            using var epResp = await client.PostAsJsonAsync(
                "/v1/endpoints",
                new CreateEndpointRequest($"http://127.0.0.1:9999/race/{iteration}", $"Race {iteration}", ["*"], 8, true));
            epResp.EnsureSuccessStatusCode();
            var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

            for (var e = 0; e < 4; e++)
            {
                using var evResp = await client.PostAsJsonAsync(
                    "/v1/events",
                    new { eventType = "race.event", payload = new { iteration, e } });
                evResp.EnsureSuccessStatusCode();
            }

            IReadOnlyList<ClaimedDelivery> claimed;
            await using (var claimScope = workerHost.Services.CreateAsyncScope())
            {
                var claimer = claimScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
                claimed = await claimer.ClaimBatchAsync($"race-worker-{iteration}", 10);
            }

            claimed.Count.ShouldBe(4);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var deleteTask = Task.Run(async () =>
            {
                using var deleteClient = apiFactory.CreateClient();
                deleteClient.AuthorizeWithBearer(tenant.ApiKey.Secret);
                await gate.Task;
                using var delResp = await deleteClient.DeleteAsync(new Uri($"/v1/endpoints/{endpoint.Id}", UriKind.Relative));
                delResp.StatusCode.ShouldBe(HttpStatusCode.NoContent);
            });

            var writeTasks = claimed.Select(item => Task.Run(async () =>
            {
                await using var writeScope = workerHost.Services.CreateAsyncScope();
                var writer = writeScope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
                await gate.Task;
                var status = await writer.WriteResultAsync(
                    item,
                    $"race-worker-{iteration}",
                    new DeliveryAttemptResult(
                        DeliveryOutcomeKind.Success,
                        DateTimeOffset.UtcNow,
                        10,
                        200,
                        null,
                        "ok"));
                (status == DeliveryWriteStatus.Recorded || status == DeliveryWriteStatus.LeaseLost).ShouldBeTrue();
            })).ToArray();

            gate.SetResult();
            await Task.WhenAll([deleteTask, .. writeTasks]);
        }
    }

    [Fact]
    public async Task Dispatch_ReceiverReturns302Redirect_DoesNotFollowRedirectAndRecords302Failure()
    {
        var redirectTargetHits = 0;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var receiverApp = builder.Build();
        receiverApp.MapPost("/redirect-source", context =>
        {
            context.Response.StatusCode = StatusCodes.Status302Found;
            context.Response.Headers.Location = "/redirect-target";
            return Task.CompletedTask;
        });
        receiverApp.MapPost("/redirect-target", context =>
        {
            Interlocked.Increment(ref redirectTargetHits);
            context.Response.StatusCode = StatusCodes.Status200OK;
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
        var sourceUri = new Uri(new Uri(baseAddress), "/redirect-source");

        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "No Redirect Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(sourceUri.ToString(), "Redirect EP", ["*"], 8, true));
        epResp.EnsureSuccessStatusCode();

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "redirect.test", payload = new { id = 1 } });
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:MaxAttempts"] = "1"
        });
        await workerHost.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "failed";
        }, TimeSpan.FromSeconds(15), "Redirect delivery did not fail as expected.");

        await workerHost.StopAsync(CancellationToken.None);

        Volatile.Read(ref redirectTargetHits).ShouldBe(0);
        summary!.LastStatusCode.ShouldBe(302);
        summary.LastError.ShouldBe("HTTP 302");

        using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{summary.Id}", UriKind.Relative));
        var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;
        details.Attempts.ShouldHaveSingleItem().StatusCode.ShouldBe(302);
    }

    private sealed class MutableSecretConfigSource : IConfigurationSource
    {
        private readonly MutableSecretConfigProvider _provider = new();

        public IConfigurationProvider Build(IConfigurationBuilder builder) => _provider;

        public void SetSigningSecret(string secret) => _provider.SetSigningSecret(secret);

        private sealed class MutableSecretConfigProvider : ConfigurationProvider
        {
            public MutableSecretConfigProvider()
            {
                Data[$"{SampleReceiverOptions.SectionName}:{nameof(SampleReceiverOptions.SigningSecret)}"] =
                    "whsec_cGxhY2Vob2xkZXItc2VjcmV0LWtleS0zMi1ieXRlcw==";
                Data[$"{SampleReceiverOptions.SectionName}:{nameof(SampleReceiverOptions.AllowUnsigned)}"] = "false";
            }

            public void SetSigningSecret(string secret)
            {
                Data[$"{SampleReceiverOptions.SectionName}:{nameof(SampleReceiverOptions.SigningSecret)}"] = secret;
                OnReload();
            }
        }
    }

    [Fact]
    public async Task EndToEnd_ApiWorkerAndSampleReceiver_DeliversSignedWebhookAndRecordsSucceeded()
    {
        var secretConfigSource = new MutableSecretConfigSource();
        var receiverBuilder = SampleReceiverApp.CreateBuilder();
        receiverBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        receiverBuilder.Logging.ClearProviders();
        ((IConfigurationBuilder)receiverBuilder.Configuration).Add(secretConfigSource);

        var receiverApp = receiverBuilder.Build();
        receiverApp.MapEndpoints();
        await receiverApp.StartAsync();
        await using var receiverScope = receiverApp;

        var baseAddress = receiverApp.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();
        var webhookUri = new Uri(new Uri(baseAddress), "/webhook");

        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "E2E SampleReceiver Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "SampleReceiver EP", ["order.*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        secretConfigSource.SetSigningSecret(endpoint.Secret);

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "order.shipped", payload = new { orderId = 42 } });
        evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var workerHost = BuildWorkerHost();
        await workerHost.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = pPageItem(page);
            return summary?.Status == "succeeded";

            static DeliverySummaryResponse? pPageItem(PagedResponse<DeliverySummaryResponse>? p) =>
                p?.Items.SingleOrDefault();
        }, TimeSpan.FromSeconds(15), "E2E delivery to SampleReceiver did not succeed.");

        await workerHost.StopAsync(CancellationToken.None);

        using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{summary!.Id}", UriKind.Relative));
        detailsResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;
        details.AttemptCount.ShouldBe(1);
        details.LastStatusCode.ShouldBe(200);
        details.LastError.ShouldBeNull();
        details.Attempts.ShouldHaveSingleItem().StatusCode.ShouldBe(200);
    }

    [Fact]
    public async Task Dispatcher_SingleEndpointLimitedConcurrency_ClaimsNextBatchWithoutWaitingFullPollInterval()
    {
        var received = 0;
        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(async (ctx, _) =>
        {
            Interlocked.Increment(ref received);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok");
        });
        await using var receiverScope = receiverApp;

        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Wakeup Poll Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Limited Concurrency EP", ["wakeup.*"], 2, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);

        const int totalEvents = 10;
        for (var i = 0; i < totalEvents; i++)
        {
            using var evResp = await client.PostAsJsonAsync(
                "/v1/events",
                new { eventType = "wakeup.test", payload = new { index = i } });
            evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        // Inject FakeTimeProvider and a 60s poll interval that is never advanced:
        // deliveries after the first 2 can only be claimed via completion wakeup.
        var fakeTime = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var workerHost = BuildWorkerHost(
            new Dictionary<string, string?>
            {
                ["Delivery:ClaimBatchSize"] = "50",
                ["Delivery:SenderConcurrency"] = "16",
                ["Worker:ClaimPollIntervalMilliseconds"] = "60000"
            },
            configureBuilder: builder =>
            {
                builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(fakeTime));
            });

        await workerHost.StartAsync();

        await WaitUntilAsync(async () =>
        {
            await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM deliveries WHERE status = 'succeeded';",
                conn);
            return (long)(await cmd.ExecuteScalarAsync())! == totalEvents;
        }, TimeSpan.FromSeconds(15), "All 10 deliveries did not complete via completion wakeup without advancing FakeTimeProvider.");

        await workerHost.StopAsync(CancellationToken.None);

        Volatile.Read(ref received).ShouldBe(totalEvents);

        await using var verifyConn = new NpgsqlConnection(_fixture.ConnectionString);
        await verifyConn.OpenAsync();
        await using var badCmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM deliveries WHERE attempt_count <> 1 OR status <> 'succeeded';",
            verifyConn);
        ((long)(await badCmd.ExecuteScalarAsync())!).ShouldBe(0L);
    }

    [Fact]
    public async Task Dispatcher_NonSaturatedPartialBatch_DoesNotTriggerIdleClaimQueries()
    {
        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(async (ctx, _) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok");
        });
        await using var receiverScope = receiverApp;

        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "No Idle Claim Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Unsaturated EP", ["idlecheck.*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);

        const int totalEvents = 3;
        for (var i = 0; i < totalEvents; i++)
        {
            using var evResp = await client.PostAsJsonAsync(
                "/v1/events",
                new { eventType = "idlecheck.test", payload = new { index = i } });
            evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        var batchClaimCalls = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HookRelayTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "claim"
                    && Equals(activity.GetTagItem("hookrelay.claim.kind"), "batch"))
                {
                    Interlocked.Increment(ref batchClaimCalls);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var fakeTime = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var workerHost = BuildWorkerHost(
            new Dictionary<string, string?>
            {
                ["Delivery:ClaimBatchSize"] = "50",
                ["Delivery:SenderConcurrency"] = "16",
                ["Worker:ClaimPollIntervalMilliseconds"] = "60000"
            },
            configureBuilder: builder =>
            {
                builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(fakeTime));
            });

        await workerHost.StartAsync();

        await WaitUntilAsync(async () =>
        {
            await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM deliveries WHERE status = 'succeeded';",
                conn);
            return (long)(await cmd.ExecuteScalarAsync())! == totalEvents;
        }, TimeSpan.FromSeconds(15), "3 deliveries did not succeed.");

        // Allow any spurious completion-triggered claim loop to run if present.
        await Task.Delay(250);
        await workerHost.StopAsync(CancellationToken.None);

        Volatile.Read(ref batchClaimCalls).ShouldBe(1);
    }

    [Fact]
    public async Task UpdateEndpoint_UrlAndEventTypes_RoutesAndDeliversToUpdatedTarget()
    {
        var oldHits = new ConcurrentQueue<CapturedWebhook>();
        var newHits = new ConcurrentQueue<CapturedWebhook>();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var receiverApp = builder.Build();
        receiverApp.MapPost("/old", async ctx =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            oldHits.Enqueue(new CapturedWebhook(
                ctx.Request.Headers[HookRelayHeaders.Id].FirstOrDefault(),
                ctx.Request.Headers[HookRelayHeaders.EventId].FirstOrDefault(),
                ctx.Request.Headers[HookRelayHeaders.Timestamp].FirstOrDefault(),
                ctx.Request.Headers[HookRelayHeaders.Attempt].FirstOrDefault(),
                ctx.Request.Headers[HookRelayHeaders.Signature].FirstOrDefault(),
                ctx.Request.Headers.UserAgent.ToString(),
                ctx.Request.Headers["traceparent"].FirstOrDefault(),
                ms.ToArray(),
                DateTimeOffset.UtcNow));
            ctx.Response.StatusCode = StatusCodes.Status200OK;
        });
        receiverApp.MapPost("/new", async ctx =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            newHits.Enqueue(new CapturedWebhook(
                ctx.Request.Headers[HookRelayHeaders.Id].FirstOrDefault(),
                ctx.Request.Headers[HookRelayHeaders.EventId].FirstOrDefault(),
                ctx.Request.Headers[HookRelayHeaders.Timestamp].FirstOrDefault(),
                ctx.Request.Headers[HookRelayHeaders.Attempt].FirstOrDefault(),
                ctx.Request.Headers[HookRelayHeaders.Signature].FirstOrDefault(),
                ctx.Request.Headers.UserAgent.ToString(),
                ctx.Request.Headers["traceparent"].FirstOrDefault(),
                ms.ToArray(),
                DateTimeOffset.UtcNow));
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });

        await receiverApp.StartAsync();
        await using var receiverScope = receiverApp;

        var baseAddress = receiverApp.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();
        var oldUri = new Uri(new Uri(baseAddress), "/old");
        var newUri = new Uri(new Uri(baseAddress), "/new");

        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Patch Route Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var createResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(oldUri.ToString(), "Original", ["order.created"], 6, true));
        createResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var created = (await createResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var patchRequest = new HttpRequestMessage(HttpMethod.Patch, $"/v1/endpoints/{created.Id}")
        {
            Content = new StringContent(
                $$"""{"url":"{{newUri}}","eventTypes":["invoice.*"]}""",
                Encoding.UTF8,
                "application/json")
        };
        using var patchResp = await client.SendAsync(patchRequest);
        patchResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var patched = (await patchResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
        patched.Url.ShouldBe(newUri.ToString());
        patched.EventTypes.ShouldBe(["invoice.*"]);
        patched.Description.ShouldBe("Original");
        patched.MaxConcurrency.ShouldBe(6);
        patched.Status.ShouldBe("active");

        using var getResp = await client.GetAsync(new Uri($"/v1/endpoints/{created.Id}", UriKind.Relative));
        getResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var fetched = (await getResp.Content.ReadFromJsonAsync<EndpointDetailsResponse>())!;
        fetched.Url.ShouldBe(newUri.ToString());
        fetched.EventTypes.ShouldBe(["invoice.*"]);
        fetched.Description.ShouldBe("Original");
        fetched.MaxConcurrency.ShouldBe(6);

        using var skippedEvResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "order.created", payload = new { id = 1 } });
        skippedEvResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var skippedEv = (await skippedEvResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;
        skippedEv.Deliveries.ShouldBe(0);

        using var matchedEvResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "invoice.paid", payload = new { id = 2 } });
        matchedEvResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var matchedEv = (await matchedEvResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;
        matchedEv.Deliveries.ShouldBe(1);

        using var workerHost = BuildWorkerHost();
        await workerHost.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={matchedEv.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "succeeded";
        }, TimeSpan.FromSeconds(15), "Updated endpoint delivery did not succeed.");

        await workerHost.StopAsync(CancellationToken.None);

        oldHits.Count.ShouldBe(0);
        newHits.Count.ShouldBe(1);
        newHits.TryDequeue(out var delivered).ShouldBeTrue();
        WebhookVerifier.Verify(
            created.Secret,
            delivered!.DeliveryId,
            delivered.Timestamp,
            delivered.RawBody,
            delivered.Signature,
            TimeSpan.FromMinutes(5)).ShouldBeTrue();
        using var envelope = JsonDocument.Parse(delivered.RawBody);
        envelope.RootElement.GetProperty("type").GetString().ShouldBe("invoice.paid");
    }

    [Fact]
    public async Task Dispatch_UntrustedTlsCertificate_FailsAttemptAndRecordsErrorInDeliveryLog()
    {
        using var serverCert = CreateSelfSignedLoopbackCertificate();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0, listenOptions =>
            {
                listenOptions.UseHttps(serverCert);
            });
        });
        builder.Logging.ClearProviders();

        var handlerHits = 0;
        var receiverApp = builder.Build();
        receiverApp.MapPost("/hook", () =>
        {
            Interlocked.Increment(ref handlerHits);
            return Results.Ok();
        });
        await receiverApp.StartAsync();
        await using var receiverScope = receiverApp;

        var httpsBaseAddress = receiverApp.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();
        var httpsWebhookUri = new Uri(new Uri(httpsBaseAddress), "/hook");

        using var apiFactory = _fixture.Factory.WithWebHostBuilder(webBuilder =>
        {
            webBuilder.UseSetting("Delivery:AllowHttp", "false");
            webBuilder.UseSetting("Delivery:AllowPrivateNetworks", "true");
        });
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Untrusted TLS Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(httpsWebhookUri.ToString(), "Untrusted TLS EP", ["*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "tls.check", payload = new { ok = true } });
        evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        var workerLogSink = new TestLogSink();
        using var workerHost = BuildWorkerHost(
            new Dictionary<string, string?>
            {
                ["Delivery:AllowHttp"] = "false",
                ["Delivery:AllowPrivateNetworks"] = "true",
                ["Delivery:MaxAttempts"] = "1",
                ["Delivery:RequestTimeoutSeconds"] = "5"
            },
            logSink: workerLogSink);
        await workerHost.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "failed";
        }, TimeSpan.FromSeconds(15), "Untrusted TLS delivery did not reach failed status.");

        await workerHost.StopAsync(CancellationToken.None);

        Volatile.Read(ref handlerHits).ShouldBe(0);
        workerLogSink.Entries.ShouldContain(e => e.Contains("AuthenticationException", StringComparison.Ordinal));

        using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{summary!.Id}", UriKind.Relative));
        detailsResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;

        details.Status.ShouldBe("failed");
        details.AttemptCount.ShouldBe(1);
        details.LastStatusCode.ShouldBeNull();
        details.LastError.ShouldNotBeNullOrWhiteSpace();
        details.Attempts.Count.ShouldBe(1);
        details.Attempts[0].StatusCode.ShouldBeNull();
        details.Attempts[0].Error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Dispatch_RetryAcrossSecondBoundary_UpdatesTimestampAndRecomputesValidSignature()
    {
        var attemptCounter = 0;
        var capturedAttempts = new ConcurrentQueue<CapturedWebhook>();
        var (receiverApp, webhookUri) = await StartHttpReceiverAsync(async (ctx, captured) =>
        {
            capturedAttempts.Enqueue(captured);
            if (Interlocked.Increment(ref attemptCounter) == 1)
            {
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await ctx.Response.WriteAsync("retry-me", ctx.RequestAborted);
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });

        await using var receiverScope = receiverApp;
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Timestamp Rotation Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(webhookUri.ToString(), "Timestamp EP", ["*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var evResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "order.timestamp", payload = new { seq = 1 } });
        evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:BackoffBaseSeconds"] = "1.1",
            ["Delivery:BackoffFactor"] = "1.0",
            ["Delivery:BackoffCapSeconds"] = "10.0",
            ["Delivery:BackoffJitter"] = "0.0",
            ["Delivery:MaxAttempts"] = "3"
        });
        await workerHost.StartAsync();

        DeliverySummaryResponse? summary = null;
        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            summary = page?.Items.SingleOrDefault();
            return summary?.Status == "succeeded";
        }, TimeSpan.FromSeconds(15), "Delivery did not succeed across second boundary.");

        await workerHost.StopAsync(CancellationToken.None);

        var attempts = capturedAttempts.ToArray();
        attempts.Length.ShouldBe(2);
        attempts[0].DeliveryId.ShouldBe(summary!.Id.ToString("D"));
        attempts[1].DeliveryId.ShouldBe(summary.Id.ToString("D"));
        attempts.Select(w => w.Attempt).ShouldBe(["1", "2"]);

        long.TryParse(attempts[0].Timestamp, CultureInfo.InvariantCulture, out var ts1).ShouldBeTrue();
        long.TryParse(attempts[1].Timestamp, CultureInfo.InvariantCulture, out var ts2).ShouldBeTrue();
        ts2.ShouldBeGreaterThan(ts1);
        attempts[1].Signature.ShouldNotBe(attempts[0].Signature);

        WebhookVerifier.Verify(
            endpoint.Secret,
            attempts[0].DeliveryId,
            attempts[0].Timestamp,
            attempts[0].RawBody,
            attempts[0].Signature,
            TimeSpan.FromMinutes(5)).ShouldBeTrue();
        WebhookVerifier.Verify(
            endpoint.Secret,
            attempts[1].DeliveryId,
            attempts[1].Timestamp,
            attempts[1].RawBody,
            attempts[1].Signature,
            TimeSpan.FromMinutes(5)).ShouldBeTrue();
    }

    private static X509Certificate2 CreateSelfSignedLoopbackCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=localhost",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(sanBuilder.Build());

        var now = DateTimeOffset.UtcNow;
        using var ephemeral = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(7));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), password: null);
    }
}

