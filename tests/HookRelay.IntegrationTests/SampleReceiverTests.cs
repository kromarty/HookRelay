using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using HookRelay.SampleReceiver;
using HookRelay.Verification;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookRelay.IntegrationTests;

public sealed class SampleReceiverTests
{
    private const string TestSecret = "whsec_c3VwZXItc2VjcmV0LWtleS0zMi1ieXRlcy0xMjM0NTY=";

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message)> Entries => _entries.ToArray();

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(_entries);

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.Enqueue((logLevel, formatter(state, exception)));
            }
        }
    }

    private static async Task<(WebApplication App, HttpClient Client, Uri BaseAddress, RecordingLoggerProvider Logs)> StartReceiverAsync(
        IDictionary<string, string?> config,
        TimeProvider? timeProvider = null,
        Func<double>? randomDelegate = null)
    {
        var logs = new RecordingLoggerProvider();
        var builder = SampleReceiverApp.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(config);
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);

        if (timeProvider is not null)
        {
            builder.Services.RemoveAll<TimeProvider>();
            builder.Services.AddSingleton(timeProvider);
        }

        if (randomDelegate is not null)
        {
            builder.Services.RemoveAll<Func<double>>();
            builder.Services.AddSingleton(randomDelegate);
        }

        var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();

        var address = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .Single();

        var baseAddress = new Uri(address);
        var client = new HttpClient { BaseAddress = baseAddress };
        return (app, client, baseAddress, logs);
    }

    [Fact]
    public async Task StartAsync_EmptySigningSecretWithoutAllowUnsigned_ThrowsOptionsValidationException()
    {
        var builder = SampleReceiverApp.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SampleReceiver:SigningSecret"] = "",
            ["SampleReceiver:AllowUnsigned"] = "false"
        });

        await using var app = builder.Build();
        app.MapEndpoints();

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
    }

    [Theory]
    [InlineData("not-a-whsec-secret")]
    [InlineData("whsec_")]
    [InlineData("whsec_!!!invalid-base64!!!")]
    public async Task StartAsync_InvalidSigningSecret_ThrowsOptionsValidationException(string invalidSecret)
    {
        var builder = SampleReceiverApp.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SampleReceiver:SigningSecret"] = invalidSecret
        });

        await using var app = builder.Build();
        app.MapEndpoints();

        await Should.ThrowAsync<OptionsValidationException>(() => app.StartAsync());
    }

    [Fact]
    public async Task Webhook_ValidSignature_Returns200AndLogsVerifiedTrue()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var (app, client, _, logs) = await StartReceiverAsync(
            new Dictionary<string, string?>
            {
                ["SampleReceiver:SigningSecret"] = TestSecret,
                ["SampleReceiver:FailureRate"] = "0.0",
                ["SampleReceiver:TimeoutRate"] = "0.0"
            },
            timeProvider: timeProvider);

        await using (app)
        using (client)
        {
            const string deliveryId = "0194f2c8-7a31-7c10-9b5e-2d3f4a5b6c7d";
            const string eventId = "0194f2c8-7a31-7c10-9b5e-000000000001";
            const string body = """{"id":"1","type":"order.created","data":{"ok":true}}""";
            var ts = now.ToUnixTimeSeconds();
            var sig = WebhookSigner.Sign(TestSecret, deliveryId, ts, body);

            using var request = new HttpRequestMessage(HttpMethod.Post, "/webhook")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.Add(HookRelayHeaders.Id, deliveryId);
            request.Headers.Add(HookRelayHeaders.EventId, eventId);
            request.Headers.Add(HookRelayHeaders.Timestamp, ts.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add(HookRelayHeaders.Attempt, "1");
            request.Headers.Add(HookRelayHeaders.Signature, sig);

            using var response = await client.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            logs.Entries.ShouldContain(e => e.Message.Contains("verified=True", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Webhook_AllowUnsignedEnabled_AcceptsRequestAndLogsVerifiedFalse()
    {
        var (app, client, _, logs) = await StartReceiverAsync(
            new Dictionary<string, string?>
            {
                ["SampleReceiver:SigningSecret"] = "",
                ["SampleReceiver:AllowUnsigned"] = "true"
            });

        await using (app)
        using (client)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/webhook")
            {
                Content = new StringContent("""{"ping":1}""", Encoding.UTF8, "application/json")
            };
            request.Headers.Add(HookRelayHeaders.Id, "unsigned-1");

            using var response = await client.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);

            logs.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains("AllowUnsigned", StringComparison.Ordinal));
            logs.Entries.ShouldContain(e => e.Message.Contains("verified=False", StringComparison.Ordinal));
            logs.Entries.ShouldNotContain(e => e.Message.Contains("verified=True", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Webhook_InvalidSignatureOrExpiredTimestamp_Returns401()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var (app, client, _, _) = await StartReceiverAsync(
            new Dictionary<string, string?>
            {
                ["SampleReceiver:SigningSecret"] = TestSecret,
                ["SampleReceiver:TimestampToleranceSeconds"] = "300"
            },
            timeProvider: timeProvider);

        await using (app)
        using (client)
        {
            const string deliveryId = "deliv-1";
            const string body = """{"ok":true}""";

            using var invalidSigReq = new HttpRequestMessage(HttpMethod.Post, "/webhook")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            invalidSigReq.Headers.Add(HookRelayHeaders.Id, deliveryId);
            invalidSigReq.Headers.Add(HookRelayHeaders.Timestamp, now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
            invalidSigReq.Headers.Add(HookRelayHeaders.Signature, "v1=0000000000000000000000000000000000000000000000000000000000000000");

            using var invalidSigResp = await client.SendAsync(invalidSigReq);
            invalidSigResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

            var expiredTs = now.AddMinutes(-10).ToUnixTimeSeconds();
            var expiredSig = WebhookSigner.Sign(TestSecret, deliveryId, expiredTs, body);
            using var expiredReq = new HttpRequestMessage(HttpMethod.Post, "/webhook")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            expiredReq.Headers.Add(HookRelayHeaders.Id, deliveryId);
            expiredReq.Headers.Add(HookRelayHeaders.Timestamp, expiredTs.ToString(CultureInfo.InvariantCulture));
            expiredReq.Headers.Add(HookRelayHeaders.Signature, expiredSig);

            using var expiredResp = await client.SendAsync(expiredReq);
            expiredResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
    }

    [Fact]
    public async Task Webhook_ChaosFailureRate_Returns500()
    {
        var (app, client, _, _) = await StartReceiverAsync(
            new Dictionary<string, string?>
            {
                ["SampleReceiver:SigningSecret"] = "",
                ["SampleReceiver:AllowUnsigned"] = "true",
                ["SampleReceiver:FailureRate"] = "1.0",
                ["SampleReceiver:TimeoutRate"] = "0.0"
            },
            randomDelegate: () => 0.5);

        await using (app)
        using (client)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/webhook")
            {
                Content = new StringContent("""{"ping":1}""", Encoding.UTF8, "application/json")
            };
            using var response = await client.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        }
    }

    [Fact]
    public async Task Webhook_ChaosTimeoutRate_DelaysAndReturns504()
    {
        var (app, client, _, _) = await StartReceiverAsync(
            new Dictionary<string, string?>
            {
                ["SampleReceiver:SigningSecret"] = "",
                ["SampleReceiver:AllowUnsigned"] = "true",
                ["SampleReceiver:FailureRate"] = "0.0",
                ["SampleReceiver:TimeoutRate"] = "1.0",
                ["SampleReceiver:TimeoutDelayMilliseconds"] = "120"
            },
            randomDelegate: () => 0.1);

        await using (app)
        using (client)
        {
            var started = DateTimeOffset.UtcNow;
            using var request = new HttpRequestMessage(HttpMethod.Post, "/webhook")
            {
                Content = new StringContent("""{"ping":1}""", Encoding.UTF8, "application/json")
            };
            using var response = await client.SendAsync(request);
            var elapsed = DateTimeOffset.UtcNow - started;

            response.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);
            elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(80));
        }
    }

    [Fact]
    public async Task Webhook_FixedDelayMilliseconds_DelaysBeforeReturning200()
    {
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var trackingTime = new DelayTrackingTimeProvider(fakeTime, TimeSpan.FromMilliseconds(500));
        var (app, client, _, _) = await StartReceiverAsync(
            new Dictionary<string, string?>
            {
                ["SampleReceiver:SigningSecret"] = "",
                ["SampleReceiver:AllowUnsigned"] = "true",
                ["SampleReceiver:FailureRate"] = "0.0",
                ["SampleReceiver:TimeoutRate"] = "0.0",
                ["SampleReceiver:FixedDelayMilliseconds"] = "500"
            },
            timeProvider: trackingTime);

        await using (app)
        using (client)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/webhook")
            {
                Content = new StringContent("""{"ping":1}""", Encoding.UTF8, "application/json")
            };

            var responseTask = client.SendAsync(request);

            await trackingTime.DelayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fakeTime.Advance(TimeSpan.FromMilliseconds(499));
            await Task.Delay(50);
            responseTask.IsCompleted.ShouldBeFalse();

            fakeTime.Advance(TimeSpan.FromMilliseconds(1));
            using var response = await responseTask.WaitAsync(TimeSpan.FromSeconds(5));
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    private sealed class DelayTrackingTimeProvider(FakeTimeProvider inner, TimeSpan targetDelay) : TimeProvider
    {
        public TaskCompletionSource DelayStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            if (dueTime == targetDelay)
            {
                DelayStarted.TrySetResult();
            }

            return timer;
        }
    }
}
