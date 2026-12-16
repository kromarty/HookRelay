using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HookRelay.Api.Contracts;
using HookRelay.Core.Delivery;
using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Infrastructure.Observability;
using HookRelay.Infrastructure.Persistence;
using HookRelay.Verification;
using HookRelay.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Serilog;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class ObservabilityTests : IAsyncLifetime
{
    private static readonly string[] HighCardinalityTagKeys =
    [
        "tenant_id",
        "tenantId",
        "endpoint_id",
        "endpointId",
        "delivery_id",
        "deliveryId",
        "event_id",
        "eventId",
        "url",
        "url.full",
        "server.address",
        "server.port",
        "dns.question.name"
    ];

    private readonly PostgresContainerFixture _fixture;

    public ObservabilityTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync()
    {
        _fixture.Factory.LogSink.Clear();
        return _fixture.Factory.ResetDatabaseAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private WebApplicationFactory<Program> CreateLocalDeliveryApiFactory(
        IDictionary<string, string?>? extraSettings = null) =>
        _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Delivery:AllowHttp", "true");
            builder.UseSetting("Delivery:AllowPrivateNetworks", "true");
            if (extraSettings is not null)
            {
                foreach (var kvp in extraSettings)
                {
                    builder.UseSetting(kvp.Key, kvp.Value);
                }
            }
        });

    private IHost BuildWorkerHost(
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
                    .Enrich.With<HookRelayLogEnricher>()
                    .WriteTo.Sink(logSink),
                preserveStaticLogger: true);
        }

        return builder.Build();
    }

    [Fact]
    public async Task OpenTelemetryMetrics_FullLifecycleAndQueuePoll_RecordsExactMetricsWithoutHighCardinalityTags()
    {
        await using var okReceiver = await StartTestServerAsync(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });
        await using var failReceiver = await StartTestServerAsync(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await ctx.Response.WriteAsync("boom", ctx.RequestAborted);
        });

        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Metrics Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var okEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(okReceiver.Uri.ToString(), "OK EP", ["metrics.*"], 8, true));
        okEpResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var okEndpoint = (await okEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var failEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(failReceiver.Uri.ToString(), "Fail EP", ["metrics.*"], 8, true));
        failEpResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var failEndpoint = (await failEpResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        using var disabledEpResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(okReceiver.Uri.ToString(), "Disabled EP", ["other.*"], 8, false));
        disabledEpResp.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Delivery:MaxAttempts"] = "1",
            ["Circuit:FailureThreshold"] = "1"
        });
        var workerMeterFactory = workerHost.Services.GetRequiredService<IMeterFactory>();

        var measurements = new ConcurrentQueue<RecordedMetric>();
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == HookRelayTelemetry.MeterName
                    && (ReferenceEquals(instrument.Meter, HookRelayTelemetry.Meter)
                        || instrument.Meter.Scope == workerMeterFactory))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };

        meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            measurements.Enqueue(new RecordedMetric(instrument.Name, value, CopyTags(tags)));
        });
        meterListener.SetMeasurementEventCallback<int>((instrument, value, tags, _) =>
        {
            measurements.Enqueue(new RecordedMetric(instrument.Name, value, CopyTags(tags)));
        });
        meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            measurements.Enqueue(new RecordedMetric(instrument.Name, value, CopyTags(tags)));
        });
        meterListener.Start();

        // Ingest once and replay once for hookrelay.events.ingested (created=1, replayed=1).
        const string idemKey = "metrics-idem-1";
        using var firstEventResp = await SendIngestAsync(client, "metrics.test", """{"seq":1}""", idemKey);
        firstEventResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var firstEvent = (await firstEventResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var replayEventResp = await SendIngestAsync(client, "metrics.test", """{"seq":1}""", idemKey);
        replayEventResp.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await workerHost.StartAsync(cts.Token);

        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={firstEvent.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            var items = page?.Items ?? [];
            return items.Count == 2
                && items.Any(d => d.EndpointId == okEndpoint.Id && d.Status == "succeeded")
                && items.Any(d => d.EndpointId == failEndpoint.Id && d.Status == "failed");
        }, TimeSpan.FromSeconds(15), "Metrics test deliveries did not finish.");

        await workerHost.StopAsync(CancellationToken.None);

        // Enqueue one pending delivery while worker is stopped so pending gauge == 1.
        using var pendingEventResp = await SendIngestAsync(client, "metrics.pending", """{"seq":2}""", null);
        pendingEventResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        // Trigger a lease-lost metric via stale workerId.
        await using (var scope = workerHost.Services.CreateAsyncScope())
        {
            var resultWriter = scope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            var staleStatus = await resultWriter.WriteResultAsync(
                new ClaimedDelivery(
                    Guid.NewGuid(),
                    tenant.Id,
                    firstEvent.EventId,
                    okEndpoint.Id,
                    1,
                    okReceiver.Uri,
                    "metrics.test",
                    "{}",
                    DateTimeOffset.UtcNow,
                    null,
                    ["whsec_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="]),
                "stale-worker",
                new DeliveryAttemptResult(DeliveryOutcomeKind.Success, DateTimeOffset.UtcNow, 5, 200, null, "ok"));
            staleStatus.ShouldBe(DeliveryWriteStatus.LeaseLost);

            var metricsWorker = workerHost.Services.GetServices<IHostedService>()
                .OfType<QueueMetricsWorker>()
                .Single();
            await metricsWorker.PollOnceAsync(CancellationToken.None);
        }

        meterListener.RecordObservableInstruments();

        var all = measurements.ToArray();

        all.Count(m => m.Name == "hookrelay.events.ingested" && m.Tags.GetValueOrDefault("result") == "created")
            .ShouldBe(2); // firstEvent + pendingEvent
        all.Count(m => m.Name == "hookrelay.events.ingested" && m.Tags.GetValueOrDefault("result") == "replayed")
            .ShouldBe(1);
        all.Count(m => m.Name == "hookrelay.deliveries.attempts"
            && m.Tags.GetValueOrDefault("outcome") == "success"
            && m.Tags.GetValueOrDefault("status_class") == "2xx").ShouldBe(1);
        all.Count(m => m.Name == "hookrelay.deliveries.attempts"
            && m.Tags.GetValueOrDefault("outcome") == "http_error"
            && m.Tags.GetValueOrDefault("status_class") == "5xx").ShouldBe(1);
        all.Count(m => m.Name == "hookrelay.delivery.attempt.duration"
            && m.Tags.GetValueOrDefault("outcome") == "success").ShouldBe(1);
        all.Count(m => m.Name == "hookrelay.delivery.lag").ShouldBe(2);
        all.Where(m => m.Name == "hookrelay.claim.batch_size").Sum(m => m.Value).ShouldBe(2);
        all.Count(m => m.Name == "hookrelay.deliveries.failed").ShouldBe(1);
        all.Count(m => m.Name == "hookrelay.endpoints.circuit_opened").ShouldBe(1);
        all.Count(m => m.Name == "hookrelay.lease.lost").ShouldBe(1);

        // Fan-out for metrics.pending targets both okEndpoint (active) and failEndpoint (circuit_open) -> 2 pending deliveries.
        all.Last(m => m.Name == "hookrelay.deliveries.pending").Value.ShouldBe(2);
        all.Last(m => m.Name == "hookrelay.endpoints.by_status" && m.Tags.GetValueOrDefault("status") == "active").Value.ShouldBe(1);
        all.Last(m => m.Name == "hookrelay.endpoints.by_status" && m.Tags.GetValueOrDefault("status") == "circuit_open").Value.ShouldBe(1);
        all.Last(m => m.Name == "hookrelay.endpoints.by_status" && m.Tags.GetValueOrDefault("status") == "disabled").Value.ShouldBe(1);

        foreach (var metric in all)
        {
            foreach (var forbiddenKey in HighCardinalityTagKeys)
            {
                metric.Tags.ContainsKey(forbiddenKey).ShouldBeFalse(
                    $"Metric '{metric.Name}' unexpectedly included high-cardinality tag '{forbiddenKey}'.");
            }
        }
    }

    [Fact]
    public async Task OpenTelemetryTraces_IngestClaimDeliver_CreatesAllSpansAndLinksTraceparent()
    {
        var recordedActivities = new ConcurrentQueue<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HookRelayTelemetry.ActivitySourceName,
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => recordedActivities.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(activityListener);

        await using var receiver = await StartTestServerAsync(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });

        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Trace Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        // Rejected event validation should still produce an ingest span.
        using var invalidEventResp = await client.PostAsJsonAsync(
            "/v1/events",
            new { eventType = "INVALID TYPE!", payload = new { ok = true } });
        invalidEventResp.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(receiver.Uri.ToString(), "Trace EP", ["trace.*"], 8, true));
        epResp.EnsureSuccessStatusCode();

        const string incomingTraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        const string traceparent = $"00-{incomingTraceId}-00f067aa0ba902b7-01";
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent("""{"eventType":"trace.check","payload":{"ok":true}}""", Encoding.UTF8, "application/json")
        };
        req.Headers.Add("traceparent", traceparent);

        using var eventResp = await client.SendAsync(req);
        eventResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await eventResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        using var workerHost = BuildWorkerHost();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await workerHost.StartAsync(cts.Token);

        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            return page?.Items.SingleOrDefault()?.Status == "succeeded";
        }, TimeSpan.FromSeconds(15), "Trace test delivery did not succeed.");

        await workerHost.StopAsync(CancellationToken.None);

        var spans = recordedActivities.ToArray();
        var rejectedIngestSpan = spans.FirstOrDefault(a => a.OperationName == "ingest"
            && Equals(a.GetTagItem("hookrelay.ingest.status"), "validation_failed"));
        rejectedIngestSpan.ShouldNotBeNull();
        rejectedIngestSpan.Status.ShouldBe(ActivityStatusCode.Unset);

        var createdIngestSpan = spans.FirstOrDefault(a => a.OperationName == "ingest"
            && Equals(a.GetTagItem("hookrelay.ingest.status"), "created")
            && a.TraceId.ToString() == incomingTraceId);
        createdIngestSpan.ShouldNotBeNull();
        createdIngestSpan.Status.ShouldNotBe(ActivityStatusCode.Error);

        spans.ShouldContain(a => a.OperationName == "claim");

        var deliverSpan = spans.FirstOrDefault(a => a.OperationName == "deliver");
        deliverSpan.ShouldNotBeNull();
        deliverSpan.TraceId.ToString().ShouldBe(incomingTraceId);
        deliverSpan.ParentSpanId.ShouldBe(createdIngestSpan.SpanId);
        deliverSpan.Status.ShouldNotBe(ActivityStatusCode.Error);
        deliverSpan.Links.ShouldContain(l =>
            l.Context.TraceId.ToString() == incomingTraceId
            && l.Context.SpanId == createdIngestSpan.SpanId);
    }

    [Fact]
    public async Task OpenTelemetryMetrics_ExportedFromApiAndWorker_UsesSecondBucketsAndZeroHighCardinalityTags()
    {
        var apiExporter = new InMemoryMetricExporter();
        var workerExporter = new InMemoryMetricExporter();

        await using var receiver = await StartTestServerAsync(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });

        using var apiFactory = _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Delivery:AllowHttp", "true");
            builder.UseSetting("Delivery:AllowPrivateNetworks", "true");
            builder.ConfigureServices(services =>
            {
                services.ConfigureOpenTelemetryMeterProvider((_, metrics) =>
                    metrics.AddReader(new PeriodicExportingMetricReader(apiExporter, 60_000)));
            });
        });
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Buckets Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(receiver.Uri.ToString(), "Buckets EP", ["buckets.*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var evResp = await SendIngestAsync(client, "buckets.check", """{"n":1}""", null);
        evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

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
        workerBuilder.Services.ConfigureOpenTelemetryMeterProvider((_, metrics) =>
            metrics.AddReader(new PeriodicExportingMetricReader(workerExporter, 60_000)));

        using var workerHost = workerBuilder.Build();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await workerHost.StartAsync(cts.Token);

        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            return page?.Items.SingleOrDefault()?.Status == "succeeded";
        }, TimeSpan.FromSeconds(15), "Bucket check delivery did not succeed.");

        await workerHost.StopAsync(CancellationToken.None);

        apiFactory.Services.GetRequiredService<MeterProvider>().ForceFlush();
        workerHost.Services.GetRequiredService<MeterProvider>().ForceFlush();

        var exported = apiExporter.Samples.Concat(workerExporter.Samples).ToArray();
        exported.ShouldNotBeEmpty();

        var durationSample = exported.FirstOrDefault(s => s.Name == "hookrelay.delivery.attempt.duration");
        durationSample.ShouldNotBeNull();
        durationSample.BucketBounds.ShouldBe(HookRelayTelemetry.AttemptDurationBucketBoundaries.Append(double.PositiveInfinity).ToArray());

        var lagSample = exported.FirstOrDefault(s => s.Name == "hookrelay.delivery.lag");
        lagSample.ShouldNotBeNull();
        lagSample.BucketBounds.ShouldBe(HookRelayTelemetry.DeliveryLagBucketBoundaries.Append(double.PositiveInfinity).ToArray());

        foreach (var sample in exported)
        {
            sample.Name.ShouldNotStartWith("http.client.");
            sample.Name.ShouldNotStartWith("dns.");

            foreach (var forbiddenKey in HighCardinalityTagKeys)
            {
                if (sample.MeterName == "Microsoft.AspNetCore.Server.Kestrel"
                    && (forbiddenKey is "server.address" or "server.port"))
                {
                    // Kestrel server metrics report the local server bind address, not tenant endpoint URLs.
                    continue;
                }

                sample.Tags.ContainsKey(forbiddenKey).ShouldBeFalse(
                    $"Exported metric '{sample.Name}' from meter '{sample.MeterName}' contained high-cardinality tag '{forbiddenKey}'.");
            }
        }
    }

    [Fact]
    public async Task DataProtection_ProductionWithEmptyKeysPath_LogsStartupWarning()
    {
        var logSink = new TestLogSink();
        var builder = WorkerHost.CreateBuilder(["--environment", Environments.Production]);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = _fixture.ConnectionString,
            ["DataProtection:KeysPath"] = string.Empty,
            ["Worker:DatabaseReadyRetrySeconds"] = "1"
        });
        builder.Services.RemoveAll<ILoggerFactory>();
        builder.Services.RemoveAll<ILoggerProvider>();
        builder.Services.AddSerilog(
            (_, loggerConfiguration) => loggerConfiguration
                .MinimumLevel.Warning()
                .Enrich.FromLogContext()
                .Enrich.With<HookRelayLogEnricher>()
                .WriteTo.Sink(logSink),
            preserveStaticLogger: true);

        using var host = builder.Build();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await host.StartAsync(cts.Token);
        await host.StopAsync(CancellationToken.None);

        logSink.Entries.ShouldContain(e => e.Contains("DataProtection:KeysPath is not configured", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClaimBatchAsync_ExpiredInFlightReclaim_DoesNotRecordInflatedDeliveryLag()
    {
        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Lag Reclaim Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest("http://127.0.0.1:9/hook", "Lag EP", ["lag.*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);

        using var evResp = await SendIngestAsync(client, "lag.reclaim", """{"n":1}""", null);
        evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        // Simulate an expired in_flight delivery whose next_attempt_at was 2 minutes ago.
        await using (var scope = apiFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
            await db.Deliveries
                .Where(d => d.EventId == ingested.EventId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.Status, DeliveryStatus.InFlight)
                    .SetProperty(d => d.AttemptCount, 1)
                    .SetProperty(d => d.LockedBy, "crashed-worker")
                    .SetProperty(d => d.LockedUntil, DateTimeOffset.UtcNow.AddSeconds(-30))
                    .SetProperty(d => d.NextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-2)));
        }

        var lagCount = 0;
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, HookRelayTelemetry.Meter)
                    && instrument.Name == "hookrelay.delivery.lag")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        meterListener.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref lagCount));
        meterListener.Start();

        using var workerHost = BuildWorkerHost();
        await using var claimScope = workerHost.Services.CreateAsyncScope();
        var claimer = claimScope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
        var claimed = await claimer.ClaimBatchAsync("recovery-worker", 10);

        claimed.Count.ShouldBe(1);
        Volatile.Read(ref lagCount).ShouldBe(0);
    }

    [Fact]
    public async Task WorkerHealthServer_WhenSchemaReady_ReturnsOkForLiveAndReadyAndStopsCleanly()
    {
        using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Worker:HealthUrl"] = "http://127.0.0.1:0"
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await workerHost.StartAsync(cts.Token);

        var healthServer = workerHost.Services.GetRequiredService<WorkerHealthServer>();
        healthServer.ListeningAddress.ShouldNotBeNull();
        var boundAddress = healthServer.ListeningAddress;

        using (var http = new HttpClient { BaseAddress = boundAddress })
        {
            var liveResp = await http.GetAsync(new Uri("/health/live", UriKind.Relative), cts.Token);
            var readyResp = await http.GetAsync(new Uri("/health/ready", UriKind.Relative), cts.Token);

            liveResp.StatusCode.ShouldBe(HttpStatusCode.OK);
            readyResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await workerHost.StopAsync(CancellationToken.None);
        healthServer.ListeningAddress.ShouldBeNull();
    }

    [Fact]
    public async Task WorkerHealthServer_WhenPortAlreadyBound_ThrowsAndLogsError()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var busyPort = ((IPEndPoint)occupied.LocalEndpoint).Port;

        var logSink = new TestLogSink();
        using var workerHost = BuildWorkerHost(
            new Dictionary<string, string?>
            {
                ["Worker:HealthUrl"] = $"http://127.0.0.1:{busyPort}"
            },
            logSink);

        await Should.ThrowAsync<Exception>(() => workerHost.StartAsync());
        logSink.Entries.ShouldContain(e => e.Contains("Failed to start worker health endpoint server", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkerHealthServer_WhenDatabaseUnavailable_ReturnsLiveOkAndReadyServiceUnavailable()
    {
        using var unreachableListener = new TcpListener(IPAddress.Loopback, 0);
        unreachableListener.Start();
        var unusedPort = ((IPEndPoint)unreachableListener.LocalEndpoint).Port;
        unreachableListener.Stop();

        using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = $"Host=127.0.0.1;Port={unusedPort};Database=hookrelay_stub;Username=hookrelay;Password=hookrelay;Timeout=1;Command Timeout=1",
            ["Worker:HealthUrl"] = "http://127.0.0.1:0"
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await workerHost.StartAsync(cts.Token);

        try
        {
            var healthServer = workerHost.Services.GetRequiredService<WorkerHealthServer>();
            healthServer.ListeningAddress.ShouldNotBeNull();

            using var http = new HttpClient { BaseAddress = healthServer.ListeningAddress };
            var liveResp = await http.GetAsync(new Uri("/health/live", UriKind.Relative), cts.Token);
            var readyResp = await http.GetAsync(new Uri("/health/ready", UriKind.Relative), cts.Token);

            liveResp.StatusCode.ShouldBe(HttpStatusCode.OK);
            readyResp.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            await workerHost.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task WorkerHealthServer_WhenSchemaNotMigrated_ReturnsLiveOkAndReadyServiceUnavailable()
    {
        var tempDbName = $"hookrelay_unmigrated_{Guid.NewGuid():N}";
        await using (var adminConn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{tempDbName}\";", adminConn);
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            var connBuilder = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
            {
                Database = tempDbName
            };

            using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = connBuilder.ConnectionString,
                ["Worker:HealthUrl"] = "http://127.0.0.1:0"
            });
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            await workerHost.StartAsync(cts.Token);

            try
            {
                var healthServer = workerHost.Services.GetRequiredService<WorkerHealthServer>();
                healthServer.ListeningAddress.ShouldNotBeNull();

                using var http = new HttpClient { BaseAddress = healthServer.ListeningAddress };
                var liveResp = await http.GetAsync(new Uri("/health/live", UriKind.Relative), cts.Token);
                var readyResp = await http.GetAsync(new Uri("/health/ready", UriKind.Relative), cts.Token);

                liveResp.StatusCode.ShouldBe(HttpStatusCode.OK);
                readyResp.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
            }
            finally
            {
                await workerHost.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var adminConn = new NpgsqlConnection(_fixture.ConnectionString);
            await adminConn.OpenAsync();
            await using var terminateCmd = new NpgsqlCommand(
                $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{tempDbName}' AND pid <> pg_backend_pid();",
                adminConn);
            await terminateCmd.ExecuteNonQueryAsync();
            await using var dropCmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{tempDbName}\";", adminConn);
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task DataProtection_RealApiAndWorkerWithSharedKeysPath_WorkerDecryptsAndSignsWebhook()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hookrelay-dpkeys-{Guid.NewGuid():N}");

        try
        {
            string? receivedSignature = null;
            string? receivedId = null;
            string? receivedTimestamp = null;
            byte[]? receivedBody = null;

            await using var receiver = await StartTestServerAsync(async ctx =>
            {
                receivedId = ctx.Request.Headers[HookRelayHeaders.Id].FirstOrDefault();
                receivedTimestamp = ctx.Request.Headers[HookRelayHeaders.Timestamp].FirstOrDefault();
                receivedSignature = ctx.Request.Headers[HookRelayHeaders.Signature].FirstOrDefault();
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
                receivedBody = ms.ToArray();

                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
            });

            using var apiFactory = CreateLocalDeliveryApiFactory(new Dictionary<string, string?>
            {
                ["DataProtection:KeysPath"] = tempDir
            });
            using var client = apiFactory.CreateClient();

            var tenant = await TestApiHelpers.CreateTenantAsync(client, "DP Shared Tenant");
            client.AuthorizeWithBearer(tenant.ApiKey.Secret);

            using var epResp = await client.PostAsJsonAsync(
                "/v1/endpoints",
                new CreateEndpointRequest(receiver.Uri.ToString(), "Shared DP EP", ["dp.*"], 8, true));
            epResp.StatusCode.ShouldBe(HttpStatusCode.Created);
            var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

            using var evResp = await SendIngestAsync(client, "dp.check", """{"ok":true}""", null);
            evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

            using var workerHost = BuildWorkerHost(new Dictionary<string, string?>
            {
                ["DataProtection:KeysPath"] = tempDir
            });
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await workerHost.StartAsync(cts.Token);

            await WaitUntilAsync(async () =>
            {
                using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
                var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
                return page?.Items.SingleOrDefault()?.Status == "succeeded";
            }, TimeSpan.FromSeconds(15), "Delivery with shared DataProtection:KeysPath did not succeed.");

            await workerHost.StopAsync(CancellationToken.None);

            WebhookVerifier.Verify(
                endpoint.Secret,
                receivedId,
                receivedTimestamp,
                receivedBody!,
                receivedSignature).ShouldBeTrue();
            Directory.EnumerateFiles(tempDir, "key-*.xml").ShouldNotBeEmpty();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SerilogEnricher_SuccessAndFailurePaths_NeverLeaksSecretsAndEmitsTraceContext()
    {
        var attempts = 0;
        string? observedSignature = null;
        await using var receiver = await StartTestServerAsync(async ctx =>
        {
            observedSignature = ctx.Request.Headers[HookRelayHeaders.Signature].FirstOrDefault();
            if (Interlocked.Increment(ref attempts) == 1)
            {
                // Abort the connection so WebhookSender emits a HookRelay.* network-error warning log inside the deliver span.
                ctx.Abort();
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });

        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        // Exercise invalid admin & bearer auth attempts.
        const string badAdminKey = "invalid-admin-secret-for-log-test";
        using (var badAdminReq = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants")
        {
            Content = new StringContent("""{"name":"Denied"}""", Encoding.UTF8, "application/json")
        })
        {
            badAdminReq.Headers.Add("X-Admin-Key", badAdminKey);
            using var badAdminResp = await client.SendAsync(badAdminReq);
            badAdminResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        const string badBearerKey = "hr_live_invalid1234567890badtoken";
        using (var badBearerReq = new HttpRequestMessage(HttpMethod.Get, "/v1/endpoints"))
        {
            badBearerReq.Headers.Add("Authorization", $"Bearer {badBearerKey}");
            using var badBearerResp = await client.SendAsync(badBearerReq);
            badBearerResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Log Security Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(receiver.Uri.ToString(), "Secure EP", ["sec.*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

        const string incomingTraceId = "6c9e4f2a1b3d4e5f60718293a4b5c6d7";
        const string traceparent = $"00-{incomingTraceId}-00f067aa0ba902b7-01";
        using var evReq = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent("""{"eventType":"sec.audit","payload":{"item":"ok"}}""", Encoding.UTF8, "application/json")
        };
        evReq.Headers.Add("traceparent", traceparent);
        using var evResp = await client.SendAsync(evReq);
        evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        var workerLogSink = new TestLogSink();
        using var workerHost = BuildWorkerHost(
            new Dictionary<string, string?>
            {
                ["Delivery:BackoffBaseSeconds"] = "0.05",
                ["Delivery:BackoffCapSeconds"] = "0.1",
                ["Delivery:BackoffJitter"] = "0.0"
            },
            workerLogSink);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await workerHost.StartAsync(cts.Token);

        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            return page?.Items.SingleOrDefault()?.Status == "succeeded";
        }, TimeSpan.FromSeconds(15), "Log security delivery did not succeed.");

        await workerHost.StopAsync(CancellationToken.None);

        observedSignature.ShouldNotBeNullOrWhiteSpace();

        var apiLogs = _fixture.Factory.LogSink.Entries.ToArray();
        var workerLogs = workerLogSink.Entries.ToArray();
        var allLogs = apiLogs.Concat(workerLogs).ToArray();
        allLogs.ShouldNotBeEmpty();

        foreach (var entry in allLogs)
        {
            entry.ShouldNotContain(DatabaseApiFactory.AdminKey);
            entry.ShouldNotContain(badAdminKey);
            entry.ShouldNotContain(badBearerKey);
            entry.ShouldNotContain(tenant.ApiKey.Secret);
            entry.ShouldNotContain(endpoint.Secret);
            entry.ShouldNotContain("whsec_");
            entry.ShouldNotContain(observedSignature);
            entry.ShouldNotContain("v1=");
        }

        // Verify HookRelay.* logs from both Api and Worker emit non-empty TraceId & SpanId matching incomingTraceId.
        var apiHookRelayTraces = ExtractHookRelayLogTraceContexts(apiLogs);
        apiHookRelayTraces.ShouldContain(t => t.TraceId == incomingTraceId && IsValidHex(t.SpanId, 16));

        var workerHookRelayTraces = ExtractHookRelayLogTraceContexts(workerLogs);
        workerHookRelayTraces.ShouldContain(t => t.TraceId == incomingTraceId && IsValidHex(t.SpanId, 16));
    }

    [Fact]
    public async Task SerilogEnricher_DeadLetterAndCircuitOpenLogs_EmitEventTraceContext()
    {
        await using var receiver = await StartTestServerAsync(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await ctx.Response.WriteAsync("always failing", ctx.RequestAborted);
        });

        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Trace ResultWriter Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(receiver.Uri.ToString(), "Fail EP", ["dlq.*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);

        const string incomingTraceId = "7a8b9c0d1e2f3a4b5c6d7e8f90123456";
        const string traceparent = $"00-{incomingTraceId}-1122334455667788-01";
        using var evReq = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent("""{"eventType":"dlq.trace","payload":{"ok":false}}""", Encoding.UTF8, "application/json")
        };
        evReq.Headers.Add("traceparent", traceparent);
        using var evResp = await client.SendAsync(evReq);
        evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        var workerLogSink = new TestLogSink();
        using var workerHost = BuildWorkerHost(
            new Dictionary<string, string?>
            {
                ["Delivery:MaxAttempts"] = "1",
                ["Circuit:FailureThreshold"] = "1"
            },
            workerLogSink);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await workerHost.StartAsync(cts.Token);

        await WaitUntilAsync(async () =>
        {
            using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
            var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
            return page?.Items.SingleOrDefault()?.Status == "failed";
        }, TimeSpan.FromSeconds(15), "Delivery did not transition to failed.");

        await workerHost.StopAsync(CancellationToken.None);

        var resultWriterTraces = ExtractHookRelayLogTraceContexts(
            workerLogSink.Entries,
            requiredSourceContext: "HookRelay.Infrastructure.Deliveries.DeliveryResultWriter");
        resultWriterTraces.Count.ShouldBeGreaterThanOrEqualTo(2);
        resultWriterTraces.ShouldAllBe(t => t.TraceId == incomingTraceId && IsValidHex(t.SpanId, 16));

        var deadLetterTraces = ExtractHookRelayLogTraceContexts(
            workerLogSink.Entries.Where(e => e.Contains("moved to failed", StringComparison.Ordinal)),
            requiredSourceContext: "HookRelay.Infrastructure.Deliveries.DeliveryResultWriter");
        deadLetterTraces.ShouldHaveSingleItem();

        var circuitOpenTraces = ExtractHookRelayLogTraceContexts(
            workerLogSink.Entries.Where(e => e.Contains("Circuit opened for endpoint", StringComparison.Ordinal)),
            requiredSourceContext: "HookRelay.Infrastructure.Deliveries.DeliveryResultWriter");
        circuitOpenTraces.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task SerilogEnricher_LeaseLostLog_EmitsEventTraceContext()
    {
        var requestArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var receiver = await StartTestServerAsync(async ctx =>
        {
            requestArrived.TrySetResult();
            await allowResponse.Task.WaitAsync(ctx.RequestAborted);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });

        using var apiFactory = CreateLocalDeliveryApiFactory();
        using var client = apiFactory.CreateClient();

        var tenant = await TestApiHelpers.CreateTenantAsync(client, "Trace LeaseLost Tenant");
        client.AuthorizeWithBearer(tenant.ApiKey.Secret);

        using var epResp = await client.PostAsJsonAsync(
            "/v1/endpoints",
            new CreateEndpointRequest(receiver.Uri.ToString(), "LeaseLost EP", ["lease.*"], 8, true));
        epResp.StatusCode.ShouldBe(HttpStatusCode.Created);

        const string incomingTraceId = "8b9c0d1e2f3a4b5c6d7e8f9012345678";
        const string traceparent = $"00-{incomingTraceId}-2233445566778899-01";
        using var evReq = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent("""{"eventType":"lease.trace","payload":{"ok":true}}""", Encoding.UTF8, "application/json")
        };
        evReq.Headers.Add("traceparent", traceparent);
        using var evResp = await client.SendAsync(evReq);
        evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

        var workerLogSink = new TestLogSink();
        using var workerHost = BuildWorkerHost(logSink: workerLogSink);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await workerHost.StartAsync(cts.Token);

        try
        {
            await requestArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
            {
                await conn.OpenAsync();
                await using var stealCmd = new NpgsqlCommand(
                    """
                    UPDATE deliveries
                    SET locked_by = 'stealing-worker',
                        attempt_count = attempt_count + 1,
                        locked_until = now() + interval '5 minutes'
                    WHERE event_id = @eventId
                      AND status = 'in_flight';
                    """,
                    conn);
                stealCmd.Parameters.AddWithValue("eventId", ingested.EventId);
                (await stealCmd.ExecuteNonQueryAsync()).ShouldBe(1);
            }

            allowResponse.SetResult();

            await WaitUntilAsync(
                () => Task.FromResult(workerLogSink.Entries.Any(e => e.Contains("Lost lease for delivery", StringComparison.Ordinal))),
                TimeSpan.FromSeconds(10),
                "Worker did not log Lost lease for delivery.");
        }
        finally
        {
            allowResponse.TrySetResult();
            await workerHost.StopAsync(CancellationToken.None);
        }

        var leaseLostTraces = ExtractHookRelayLogTraceContexts(
            workerLogSink.Entries.Where(e => e.Contains("Lost lease for delivery", StringComparison.Ordinal)),
            requiredSourceContext: "HookRelay.Infrastructure.Deliveries.DeliveryResultWriter");
        var trace = leaseLostTraces.ShouldHaveSingleItem();
        trace.TraceId.ShouldBe(incomingTraceId);
        IsValidHex(trace.SpanId, 16).ShouldBeTrue();
    }

    private static List<(string SourceContext, string? TraceId, string? SpanId)> ExtractHookRelayLogTraceContexts(
        IEnumerable<string> entries,
        string? requiredSourceContext = null)
    {
        var result = new List<(string SourceContext, string? TraceId, string? SpanId)>();
        foreach (var entry in entries)
        {
            var jsonStart = entry.LastIndexOf(" | {", StringComparison.Ordinal);
            if (jsonStart < 0)
            {
                continue;
            }

            var jsonPart = entry[(jsonStart + 3)..];
            using var doc = JsonDocument.Parse(jsonPart);
            var root = doc.RootElement;
            if (!root.TryGetProperty("SourceContext", out var sourceProp))
            {
                continue;
            }

            var sourceContext = sourceProp.GetString() ?? string.Empty;
            if (!sourceContext.StartsWith("HookRelay.", StringComparison.Ordinal))
            {
                continue;
            }

            if (requiredSourceContext is not null && !string.Equals(sourceContext, requiredSourceContext, StringComparison.Ordinal))
            {
                continue;
            }

            var traceId = root.TryGetProperty("TraceId", out var traceProp) ? traceProp.GetString() : null;
            var spanId = root.TryGetProperty("SpanId", out var spanProp) ? spanProp.GetString() : null;
            result.Add((sourceContext, traceId, spanId));
        }

        return result;
    }

    private static bool IsValidHex(string? value, int expectedLength) =>
        value is not null
        && value.Length == expectedLength
        && Regex.IsMatch(value, "^[0-9a-f]+$")
        && value.Any(c => c != '0');

    private static Task<HttpResponseMessage> SendIngestAsync(
        HttpClient client,
        string eventType,
        string payloadJson,
        string? idempotencyKey)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/events")
        {
            Content = new StringContent(
                $$"""{"eventType":"{{eventType}}","payload":{{payloadJson}}}""",
                Encoding.UTF8,
                "application/json")
        };

        if (idempotencyKey is not null)
        {
            req.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return client.SendAsync(req);
    }

    private static Dictionary<string, string?> CopyTags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dict = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            dict[tag.Key] = tag.Value?.ToString();
        }

        return dict;
    }

    private static async Task<RunningReceiver> StartTestServerAsync(RequestDelegate handler)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        app.MapPost("/webhook", handler);
        await app.StartAsync();

        var address = app.Urls.First();
        return new RunningReceiver(app, new Uri($"{address.TrimEnd('/')}/webhook"));
    }

    private static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        TimeSpan timeout,
        string failureMessage)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException(failureMessage);
    }

    private sealed record RecordedMetric(string Name, double Value, IReadOnlyDictionary<string, string?> Tags);

    private sealed record ExportedMetricSample(
        string MeterName,
        string Name,
        IReadOnlyDictionary<string, string?> Tags,
        double[] BucketBounds);

    private sealed class InMemoryMetricExporter : BaseExporter<Metric>
    {
        public ConcurrentQueue<ExportedMetricSample> Samples { get; } = new();

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var tag in point.Tags)
                    {
                        tags[tag.Key] = tag.Value?.ToString();
                    }

                    var bounds = new List<double>();
                    if (metric.MetricType == MetricType.Histogram)
                    {
                        foreach (var bucket in point.GetHistogramBuckets())
                        {
                            bounds.Add(bucket.ExplicitBound);
                        }
                    }

                    Samples.Enqueue(new ExportedMetricSample(metric.MeterName, metric.Name, tags, [.. bounds]));
                }
            }

            return ExportResult.Success;
        }
    }

    private sealed class RunningReceiver : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public RunningReceiver(WebApplication app, Uri uri)
        {
            _app = app;
            Uri = uri;
        }

        public Uri Uri { get; }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
