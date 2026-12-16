using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HookRelay.Api.Contracts;
using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Persistence;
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
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed partial class ProcessCrashRecoveryTests : IAsyncLifetime
{
    private const string ProcessAdminKey = "process-crash-test-admin-key";
    private readonly PostgresContainerFixture _fixture;

    public ProcessCrashRecoveryTests(PostgresContainerFixture fixture)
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
    public async Task ApiProcessKill_After202Accepted_EventPersistsAndWorkerDelivers()
    {
        var deliveredTcs = new TaskCompletionSource<(string DeliveryId, string Attempt, string Body, string? Timestamp, string? Signature)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var (receiverApp, webhookUri) = await StartReceiverAsync(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync(ctx.RequestAborted);
            deliveredTcs.TrySetResult((
                ctx.Request.Headers[HookRelayHeaders.Id].ToString(),
                ctx.Request.Headers[HookRelayHeaders.Attempt].ToString(),
                body,
                ctx.Request.Headers[HookRelayHeaders.Timestamp].FirstOrDefault(),
                ctx.Request.Headers[HookRelayHeaders.Signature].FirstOrDefault()));

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("ok", ctx.RequestAborted);
        });

        await using var receiverScope = receiverApp;
        var tempKeysDir = CreateTempKeysDirectory();

        try
        {
            Guid eventId;
            string endpointSecret;
            var (apiDll, apiDir) = ResolvePublishedOrBuiltBinary("HookRelay.Api");

            using (var apiProcess = StartChildDotnetProcess(
                apiDll,
                apiDir,
                new Dictionary<string, string?>
                {
                    ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
                    ["Database__ConnectionString"] = _fixture.ConnectionString,
                    ["Database__AutoMigrate"] = "false",
                    ["Admin__ApiKey"] = ProcessAdminKey,
                    ["Delivery__AllowHttp"] = "true",
                    ["Delivery__AllowPrivateNetworks"] = "true",
                    ["DataProtection__KeysPath"] = tempKeysDir,
                    ["DataProtection__RequireKeysPath"] = "true"
                }))
            {
                var baseUrl = await apiProcess.WaitForListeningAddressAsync(TimeSpan.FromSeconds(20));

                using var httpClient = new HttpClient { BaseAddress = baseUrl };
                await WaitUntilAsync(async () =>
                {
                    try
                    {
                        using var readyResp = await httpClient.GetAsync(new Uri("/health/ready", UriKind.Relative));
                        return readyResp.StatusCode == HttpStatusCode.OK;
                    }
                    catch (HttpRequestException)
                    {
                        return false;
                    }
                }, TimeSpan.FromSeconds(15), $"API process did not become ready. Logs:\n{apiProcess.DumpLogs()}");

                var tenant = await CreateTenantAsync(httpClient, ProcessAdminKey, "Api Crash Tenant");
                httpClient.AuthorizeWithBearer(tenant.ApiKey.Secret);

                using var epResp = await httpClient.PostAsJsonAsync(
                    "/v1/endpoints",
                    new CreateEndpointRequest(webhookUri.ToString(), "Api Crash EP", ["*"], 8, true));
                epResp.StatusCode.ShouldBe(HttpStatusCode.Created);
                var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;
                endpointSecret = endpoint.Secret;

                using var evResp = await httpClient.PostAsJsonAsync(
                    "/v1/events",
                    new { eventType = "process.crash", payload = new { source = "api-kill" } });
                evResp.StatusCode.ShouldBe(HttpStatusCode.Accepted);
                var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;
                eventId = ingested.EventId;

                await apiProcess.KillAndWaitAsync();
            }

            await using (var verifyScope = _fixture.Factory.Services.CreateAsyncScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
                var persistedEvent = await db.Events.AsNoTracking().SingleOrDefaultAsync(e => e.Id == eventId);
                persistedEvent.ShouldNotBeNull();

                var persistedDelivery = await db.Deliveries.AsNoTracking().SingleOrDefaultAsync(d => d.EventId == eventId);
                persistedDelivery.ShouldNotBeNull();
                persistedDelivery.Status.ShouldBe(DeliveryStatus.Pending);
            }

            using var workerHost = BuildWorkerHost(tempKeysDir);
            await workerHost.StartAsync();

            try
            {
                var received = await deliveredTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
                received.Attempt.ShouldBe("1");
                WebhookVerifier.Verify(
                    endpointSecret,
                    received.DeliveryId,
                    received.Timestamp,
                    received.Body,
                    received.Signature,
                    TimeSpan.FromMinutes(5)).ShouldBeTrue();

                await WaitUntilAsync(async () =>
                {
                    await using var scope = _fixture.Factory.Services.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
                    var d = await db.Deliveries.AsNoTracking().SingleAsync(x => x.EventId == eventId);
                    return d.Status == DeliveryStatus.Succeeded;
                }, TimeSpan.FromSeconds(15), "Delivery did not transition to Succeeded after API process kill.");
            }
            finally
            {
                await workerHost.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            CleanupTempDirectory(tempKeysDir);
        }
    }

    [Fact]
    public async Task WorkerProcessKill_MidFlightHttpAttempt_SecondWorkerDeliversAfterLeaseExpires()
    {
        var firstHitReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHitReached = new TaskCompletionSource<(string DeliveryId, string Attempt, string Body, string? Timestamp, string? Signature)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var hits = 0;

        var (receiverApp, webhookUri) = await StartReceiverAsync(async ctx =>
        {
            var current = Interlocked.Increment(ref hits);
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync(ctx.RequestAborted);

            if (current == 1)
            {
                firstHitReached.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), ctx.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                    // Worker 1 OS process was killed mid-flight.
                }

                return;
            }

            secondHitReached.TrySetResult((
                ctx.Request.Headers[HookRelayHeaders.Id].ToString(),
                ctx.Request.Headers[HookRelayHeaders.Attempt].ToString(),
                body,
                ctx.Request.Headers[HookRelayHeaders.Timestamp].FirstOrDefault(),
                ctx.Request.Headers[HookRelayHeaders.Signature].FirstOrDefault()));

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            await ctx.Response.WriteAsync("recovered", ctx.RequestAborted);
        });

        await using var receiverScope = receiverApp;
        var tempKeysDir = CreateTempKeysDirectory();

        try
        {
            using var apiFactory = CreateLocalDeliveryApiFactory(tempKeysDir);
            using var client = apiFactory.CreateClient();

            var tenant = await TestApiHelpers.CreateTenantAsync(client, "Worker Process Crash Tenant");
            client.AuthorizeWithBearer(tenant.ApiKey.Secret);

            using var epResp = await client.PostAsJsonAsync(
                "/v1/endpoints",
                new CreateEndpointRequest(webhookUri.ToString(), "Worker Crash EP", ["*"], 8, true));
            epResp.EnsureSuccessStatusCode();
            var endpoint = (await epResp.Content.ReadFromJsonAsync<CreateEndpointResponse>())!;

            using var evResp = await client.PostAsJsonAsync(
                "/v1/events",
                new { eventType = "worker.kill", payload = new { ok = true } });
            evResp.EnsureSuccessStatusCode();
            var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

            var (workerDll, workerDir) = ResolvePublishedOrBuiltBinary("HookRelay.Worker");

            using (var worker1Process = StartChildDotnetProcess(
                workerDll,
                workerDir,
                new Dictionary<string, string?>
                {
                    ["Database__ConnectionString"] = _fixture.ConnectionString,
                    ["Delivery__AllowHttp"] = "true",
                    ["Delivery__AllowPrivateNetworks"] = "true",
                    ["Delivery__LeaseSeconds"] = "10",
                    ["Delivery__RequestTimeoutSeconds"] = "8",
                    ["Worker__ClaimPollIntervalMilliseconds"] = "50",
                    ["Worker__DatabaseReadyRetrySeconds"] = "1",
                    ["DataProtection__KeysPath"] = tempKeysDir,
                    ["DataProtection__RequireKeysPath"] = "true"
                }))
            {
                await firstHitReached.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await worker1Process.KillAndWaitAsync();
            }

            await using (var verifyScope = apiFactory.Services.CreateAsyncScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<HookRelayDbContext>();
                var stuck = await db.Deliveries.AsNoTracking().SingleAsync(d => d.EventId == ingested.EventId);
                stuck.Status.ShouldBe(DeliveryStatus.InFlight);
                stuck.AttemptCount.ShouldBe(1);
                stuck.LockedBy.ShouldNotBeNullOrWhiteSpace();
                stuck.LockedUntil.ShouldNotBeNull();
            }

            using var worker2Host = BuildWorkerHost(
                tempKeysDir,
                new Dictionary<string, string?>
                {
                    ["Delivery:LeaseSeconds"] = "10",
                    ["Delivery:RequestTimeoutSeconds"] = "8",
                    ["Worker:ClaimPollIntervalMilliseconds"] = "50"
                });
            await worker2Host.StartAsync();

            try
            {
                var received = await secondHitReached.Task.WaitAsync(TimeSpan.FromSeconds(25));
                received.Attempt.ShouldBe("2");
                WebhookVerifier.Verify(
                    endpoint.Secret,
                    received.DeliveryId,
                    received.Timestamp,
                    received.Body,
                    received.Signature,
                    TimeSpan.FromMinutes(5)).ShouldBeTrue();

                await WaitUntilAsync(async () =>
                {
                    using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
                    var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
                    return page?.Items.SingleOrDefault()?.Status == "succeeded";
                }, TimeSpan.FromSeconds(15), "Worker 2 did not complete delivery after Worker 1 process kill.");
            }
            finally
            {
                await worker2Host.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            CleanupTempDirectory(tempKeysDir);
        }
    }

    [Fact]
    public async Task WorkerProcess_EnvironmentVariableOverridesAppSettingsDeliveryMaxAttempts()
    {
        var (workerDll, workerDir) = ResolvePublishedOrBuiltBinary("HookRelay.Worker");

        // Confirm appsettings.json in the worker WorkingDirectory specifies the baseline default MaxAttempts = 8.
        var appSettingsPath = Path.Combine(workerDir, "appsettings.json");
        File.Exists(appSettingsPath).ShouldBeTrue();
        using (var appSettingsDoc = JsonDocument.Parse(await File.ReadAllTextAsync(appSettingsPath)))
        {
            appSettingsDoc.RootElement.GetProperty("Delivery").GetProperty("MaxAttempts").GetInt32().ShouldBe(8);
        }

        var (receiverApp, webhookUri) = await StartReceiverAsync(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await ctx.Response.WriteAsync("always-500", ctx.RequestAborted);
        });

        await using var receiverScope = receiverApp;
        var tempKeysDir = CreateTempKeysDirectory();

        try
        {
            using var apiFactory = CreateLocalDeliveryApiFactory(tempKeysDir);
            using var client = apiFactory.CreateClient();

            var tenant = await TestApiHelpers.CreateTenantAsync(client, "Env Override Tenant");
            client.AuthorizeWithBearer(tenant.ApiKey.Secret);

            using var epResp = await client.PostAsJsonAsync(
                "/v1/endpoints",
                new CreateEndpointRequest(webhookUri.ToString(), "Env Override EP", ["*"], 8, true));
            epResp.EnsureSuccessStatusCode();

            using var evResp = await client.PostAsJsonAsync(
                "/v1/events",
                new { eventType = "env.override", payload = new { ok = false } });
            evResp.EnsureSuccessStatusCode();
            var ingested = (await evResp.Content.ReadFromJsonAsync<IngestEventResponse>())!;

            using var workerProcess = StartChildDotnetProcess(
                workerDll,
                workerDir,
                new Dictionary<string, string?>
                {
                    ["Database__ConnectionString"] = _fixture.ConnectionString,
                    ["Delivery__AllowHttp"] = "true",
                    ["Delivery__AllowPrivateNetworks"] = "true",
                    ["Delivery__MaxAttempts"] = "2",
                    ["Delivery__BackoffBaseSeconds"] = "0.05",
                    ["Delivery__BackoffFactor"] = "1.0",
                    ["Delivery__BackoffJitter"] = "0.0",
                    ["Worker__ClaimPollIntervalMilliseconds"] = "25",
                    ["Worker__DatabaseReadyRetrySeconds"] = "1",
                    ["DataProtection__KeysPath"] = tempKeysDir,
                    ["DataProtection__RequireKeysPath"] = "true"
                });

            DeliverySummaryResponse? summary = null;
            await WaitUntilAsync(async () =>
            {
                if (workerProcess.HasExited)
                {
                    throw new InvalidOperationException(
                        $"Worker process exited prematurely with code {workerProcess.ExitCode}.\nLogs:\n{workerProcess.DumpLogs()}");
                }

                using var resp = await client.GetAsync(new Uri($"/v1/deliveries?eventId={ingested.EventId}", UriKind.Relative));
                var page = await resp.Content.ReadFromJsonAsync<PagedResponse<DeliverySummaryResponse>>();
                summary = page?.Items.SingleOrDefault();
                return summary?.Status == "failed";
            }, TimeSpan.FromSeconds(20), $"Delivery did not fail after 2 attempts. Worker logs:\n{workerProcess.DumpLogs()}");

            await workerProcess.KillAndWaitAsync();

            using var detailsResp = await client.GetAsync(new Uri($"/v1/deliveries/{summary!.Id}", UriKind.Relative));
            detailsResp.StatusCode.ShouldBe(HttpStatusCode.OK);
            var details = (await detailsResp.Content.ReadFromJsonAsync<DeliveryDetailsResponse>())!;

            details.Status.ShouldBe("failed");
            details.AttemptCount.ShouldBe(2);
            details.Attempts.Count.ShouldBe(2);
        }
        finally
        {
            CleanupTempDirectory(tempKeysDir);
        }
    }

    private WebApplicationFactory<Program> CreateLocalDeliveryApiFactory(string dataProtectionKeysPath) =>
        _fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Delivery:AllowHttp", "true");
            builder.UseSetting("Delivery:AllowPrivateNetworks", "true");
            builder.UseSetting("DataProtection:KeysPath", dataProtectionKeysPath);
            builder.UseSetting("DataProtection:RequireKeysPath", "true");
        });

    private IHost BuildWorkerHost(
        string dataProtectionKeysPath,
        IDictionary<string, string?>? overrides = null)
    {
        var builder = WorkerHost.CreateBuilder();
        var config = new Dictionary<string, string?>
        {
            ["OpenTelemetry:EnableOtlpExporter"] = "false",
            ["Database:ConnectionString"] = _fixture.ConnectionString,
            ["Delivery:AllowHttp"] = "true",
            ["Delivery:AllowPrivateNetworks"] = "true",
            ["DataProtection:KeysPath"] = dataProtectionKeysPath,
            ["DataProtection:RequireKeysPath"] = "true",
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
        return builder.Build();
    }

    private static (string DllPath, string WorkingDir) ResolvePublishedOrBuiltBinary(string projectName)
    {
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory);
        var tfm = baseDir.Name;
        var config = baseDir.Parent?.Name ?? "Release";

        var dir = baseDir;
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HookRelay.slnx")))
        {
            dir = dir.Parent;
        }

        if (dir is null)
        {
            throw new DirectoryNotFoundException("Could not locate repository root containing HookRelay.slnx.");
        }

        var workingDir = Path.Combine(dir.FullName, "src", projectName, "bin", config, tfm);
        var dllPath = Path.Combine(workingDir, $"{projectName}.dll");

        if (!File.Exists(dllPath))
        {
            throw new FileNotFoundException($"Expected compiled binary at '{dllPath}'.", dllPath);
        }

        return (dllPath, workingDir);
    }

    private static ManagedChildProcess StartChildDotnetProcess(
        string dllPath,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> envOverrides)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(dllPath);

        // Isolate from Development appsettings and dotnet user-secrets.
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        startInfo.Environment["DOTNET_ENVIRONMENT"] = "Production";
        startInfo.Environment["OpenTelemetry__EnableOtlpExporter"] = "false";

        foreach (var kvp in envOverrides)
        {
            if (kvp.Value is null)
            {
                startInfo.Environment.Remove(kvp.Key);
            }
            else
            {
                startInfo.Environment[kvp.Key] = kvp.Value;
            }
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var managed = new ManagedChildProcess(process);
        process.OutputDataReceived += (_, e) => managed.OnOutputLine(e.Data);
        process.ErrorDataReceived += (_, e) => managed.OnErrorLine(e.Data);

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start child dotnet process for '{dllPath}'.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return managed;
    }

    private static async Task<CreateTenantResponse> CreateTenantAsync(HttpClient client, string adminKey, string name)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants")
        {
            Content = JsonContent.Create(new CreateTenantRequest(name))
        };
        request.Headers.Add("X-Admin-Key", adminKey);

        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<CreateTenantResponse>())!;
    }

    private static async Task<(WebApplication App, Uri WebhookUri)> StartReceiverAsync(RequestDelegate handler)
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

    private static string CreateTempKeysDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hookrelay-dpkeys-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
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

    private sealed partial class ManagedChildProcess(Process process) : IDisposable
    {
        private readonly ConcurrentQueue<string> _logs = new();
        private readonly TaskCompletionSource<Uri> _listeningUrl =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool HasExited => process.HasExited;

        public int ExitCode => process.ExitCode;

        public void OnOutputLine(string? line)
        {
            if (line is null)
            {
                return;
            }

            _logs.Enqueue("[OUT] " + line);
            if (TryParseListeningUri(line, out var uri))
            {
                _listeningUrl.TrySetResult(uri);
            }
        }

        public void OnErrorLine(string? line)
        {
            if (line is null)
            {
                return;
            }

            _logs.Enqueue("[ERR] " + line);
        }

        public async Task<Uri> WaitForListeningAddressAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            var exitTask = process.WaitForExitAsync(cts.Token);
            var completed = await Task.WhenAny(_listeningUrl.Task, exitTask);

            if (completed == _listeningUrl.Task)
            {
                return await _listeningUrl.Task;
            }

            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"API child process exited before reporting a listening address (exit code {process.ExitCode}).\nLogs:\n{DumpLogs()}");
            }

            throw new TimeoutException(
                $"Timed out after {timeout.TotalSeconds:F1}s waiting for API child process to report a listening address.\nLogs:\n{DumpLogs()}");
        }

        public async Task KillAndWaitAsync()
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        public string DumpLogs() => string.Join(Environment.NewLine, _logs);

        public void Dispose()
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
                catch (InvalidOperationException)
                {
                    // Process already exited.
                }
            }

            process.Dispose();
        }

        private static bool TryParseListeningUri(string line, out Uri uri)
        {
            uri = null!;
            var trimmed = line.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("address", out var addrProp)
                        && root.TryGetProperty("@mt", out var mtProp)
                        && mtProp.GetString()?.Contains("Now listening on:", StringComparison.Ordinal) == true
                        && Uri.TryCreate(addrProp.GetString(), UriKind.Absolute, out var parsedJsonUri))
                    {
                        uri = parsedJsonUri;
                        return true;
                    }
                }
                catch (JsonException)
                {
                    // Fall through to plain-text regex parsing.
                }
            }

            var match = PlainListeningRegex().Match(trimmed);
            if (match.Success && Uri.TryCreate(match.Groups[1].Value, UriKind.Absolute, out var parsedPlainUri))
            {
                uri = parsedPlainUri;
                return true;
            }

            return false;
        }

        [GeneratedRegex(@"Now listening on:\s+(https?://\S+)", RegexOptions.CultureInvariant)]
        private static partial Regex PlainListeningRegex();
    }
}
