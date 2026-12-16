using System.Net;
using System.Text;
using System.Text.Json;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Infrastructure.Security;
using HookRelay.Verification;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class WebhookSenderTests
{
    private const string PrimarySecret = "whsec_c3VwZXItc2VjcmV0LWtleS0zMi1ieXRlcy0xMjM0NTY=";
    private const string SecondarySecret = "whsec_YW5vdGhlci1zZWNyZXQta2V5LTMyLWJ5dGVzLTY1NA==";

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
    }

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        public byte[]? LastBodyBytes { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBodyBytes = request.Content is null
                ? []
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);

            return await responder(request, cancellationToken);
        }
    }

    private sealed class CountingStream(int totalBytes, byte fillByte) : Stream
    {
        private long _position;

        public long BytesReadTotal { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => totalBytes;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var remaining = totalBytes - _position;
            if (remaining <= 0)
            {
                return ValueTask.FromResult(0);
            }

            var toCopy = (int)Math.Min(buffer.Length, remaining);
            buffer.Span[..toCopy].Fill(fillByte);
            _position += toCopy;
            BytesReadTotal += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static ClaimedDelivery CreateClaimedDelivery(
        IReadOnlyList<string>? secrets = null,
        string? traceparent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
        string? preparationError = null)
    {
        return new ClaimedDelivery(
            Guid.Parse("0194f2c8-7a31-7c10-9b5e-2d3f4a5b6c7d"),
            Guid.Parse("0194f2c8-7a31-7c10-9b5e-000000000001"),
            Guid.Parse("0194f2c8-7a31-7c10-9b5e-000000000002"),
            Guid.Parse("0194f2c8-7a31-7c10-9b5e-000000000003"),
            2,
            new Uri("https://receiver.example.com/hook"),
            "order.created",
            """{"orderId":1234,"total":99.9}""",
            new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero),
            traceparent,
            secrets ?? [PrimarySecret],
            preparationError);
    }

    [Fact]
    public async Task SendAsync_SuccessResponse_SendsExpectedHeadersEnvelopeAndValidSignature()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 5, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var handler = new RecordingHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("accepted", Encoding.UTF8, "text/plain")
            };
            return Task.FromResult(response);
        });

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            timeProvider,
            NullLogger<WebhookSender>.Instance);

        var delivery = CreateClaimedDelivery();
        var result = await sender.SendAsync(delivery);

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Success);
        result.StatusCode.ShouldBe(200);
        result.Error.ShouldBeNull();
        result.ResponseSnippet.ShouldBe("accepted");
        result.StartedAt.ShouldBe(now);

        handler.LastRequest.ShouldNotBeNull();
        handler.LastRequest.Method.ShouldBe(HttpMethod.Post);
        handler.LastRequest.Content!.Headers.ContentType!.MediaType.ShouldBe("application/json");
        handler.LastRequest.Headers.UserAgent.ToString().ShouldBe(HookRelayHeaders.UserAgent);
        handler.LastRequest.Headers.GetValues(HookRelayHeaders.Id).Single().ShouldBe(delivery.DeliveryId.ToString("D"));
        handler.LastRequest.Headers.GetValues(HookRelayHeaders.EventId).Single().ShouldBe(delivery.EventId.ToString("D"));
        handler.LastRequest.Headers.GetValues(HookRelayHeaders.Attempt).Single().ShouldBe("2");
        handler.LastRequest.Headers.GetValues("traceparent").Single().ShouldBe(delivery.Traceparent);

        var tsHeader = handler.LastRequest.Headers.GetValues(HookRelayHeaders.Timestamp).Single();
        var sigHeader = handler.LastRequest.Headers.GetValues(HookRelayHeaders.Signature).Single();

        WebhookVerifier.Verify(
            PrimarySecret,
            delivery.DeliveryId.ToString("D"),
            tsHeader,
            handler.LastBodyBytes!,
            sigHeader,
            timeProvider: timeProvider).ShouldBeTrue();

        using var envelope = JsonDocument.Parse(handler.LastBodyBytes!);
        envelope.RootElement.GetProperty("id").GetString().ShouldBe(delivery.EventId.ToString("D"));
        envelope.RootElement.GetProperty("type").GetString().ShouldBe("order.created");
        envelope.RootElement.GetProperty("createdAt").GetDateTimeOffset().ShouldBe(delivery.EventCreatedAt);
        envelope.RootElement.GetProperty("data").GetProperty("orderId").GetInt32().ShouldBe(1234);
    }

    [Fact]
    public async Task SendAsync_MultipleSecrets_IncludesSpaceSeparatedSignatures()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 5, 0, TimeSpan.Zero));
        var handler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            timeProvider,
            NullLogger<WebhookSender>.Instance);

        var delivery = CreateClaimedDelivery([PrimarySecret, SecondarySecret], traceparent: null);
        var result = await sender.SendAsync(delivery);

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Success);
        result.ResponseSnippet.ShouldBeNull();
        handler.LastRequest!.Headers.Contains("traceparent").ShouldBeFalse();

        var tsHeader = handler.LastRequest.Headers.GetValues(HookRelayHeaders.Timestamp).Single();
        var sigHeader = handler.LastRequest.Headers.GetValues(HookRelayHeaders.Signature).Single();
        sigHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(2);

        WebhookVerifier.Verify(
            SecondarySecret,
            delivery.DeliveryId.ToString("D"),
            tsHeader,
            handler.LastBodyBytes!,
            sigHeader,
            timeProvider: timeProvider).ShouldBeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task SendAsync_NonSuccessHttpStatus_ReturnsHttpError(HttpStatusCode statusCode)
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("error body")
            }));

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.HttpError);
        result.StatusCode.ShouldBe((int)statusCode);
        result.Error.ShouldBeNull();
        result.ResponseSnippet.ShouldBe("error body");
    }

    [Fact]
    public async Task SendAsync_LargeResponseBody_CapsStreamReadAt64KbAndSnippetAt1024Bytes()
    {
        var countingStream = new CountingStream(256 * 1024, (byte)'a');
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(countingStream)
            }));

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions { ResponseSnippetBytes = 1024 }),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Success);
        countingStream.BytesReadTotal.ShouldBe(WebhookSender.MaxResponseReadBytes);
        result.ResponseSnippet.ShouldNotBeNull();
        result.ResponseSnippet.Length.ShouldBe(1024);
    }

    [Fact]
    public async Task SendAsync_ResponseWithNullBytesAndTruncatedUtf8_SanitizesSafely()
    {
        // 'П' in UTF-8 is 2 bytes (0xD0, 0x9F). With ResponseSnippetBytes = 64, split at 64 cuts inside multi-byte if offset odd.
        var payload = new byte[80];
        payload[0] = (byte)'A';
        payload[1] = 0; // null byte
        for (var i = 2; i < 80; i += 2)
        {
            payload[i] = 0xD0;
            payload[i + 1] = 0x9F;
        }
        // Shift by 1 byte so byte 63..64 splits a 2-byte UTF-8 char
        var shifted = new byte[81];
        shifted[0] = (byte)'X';
        payload.CopyTo(shifted, 1);

        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(shifted)
            }));

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions { ResponseSnippetBytes = 64 }),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Success);
        result.ResponseSnippet.ShouldNotBeNull();
        result.ResponseSnippet.ShouldNotContain("\0");
        result.ResponseSnippet.ShouldNotContain("\uFFFD");
    }

    [Fact]
    public async Task SendAsync_RequestTimesOut_ReturnsTimeoutOutcome()
    {
        var timeProvider = new FakeTimeProvider();
        var handler = new RecordingHandler(async (_, ct) =>
        {
            timeProvider.Advance(TimeSpan.FromSeconds(11));
            await Task.Delay(TimeSpan.FromSeconds(30), timeProvider, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions { RequestTimeoutSeconds = 10, LeaseSeconds = 60 }),
            timeProvider,
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Timeout);
        result.StatusCode.ShouldBeNull();
        result.Error.ShouldBe("Request timed out.");
        result.DurationMs.ShouldBe(11_000);
    }

    [Fact]
    public async Task SendAsync_HttpRequestException_ReturnsNetworkOutcome()
    {
        var handler = new RecordingHandler((_, _) =>
            throw new HttpRequestException("Connection refused"));

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Network);
        result.StatusCode.ShouldBeNull();
        result.Error.ShouldBe("Connection refused");
    }

    [Fact]
    public async Task SendAsync_PreparationError_ReturnsInternalErrorWithoutHttpCall()
    {
        var called = false;
        var handler = new RecordingHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery(
            secrets: [],
            preparationError: "Failed to decrypt endpoint signing secret."));

        called.ShouldBeFalse();
        result.Outcome.ShouldBe(DeliveryOutcomeKind.InternalError);
        result.StatusCode.ShouldBeNull();
        result.Error.ShouldBe("Failed to decrypt endpoint signing secret.");
        result.DurationMs.ShouldBe(0);
    }

    private sealed class ThrowingReadStream(Func<Exception> exceptionFactory) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw exceptionFactory();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(exceptionFactory());

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task SendAsync_StreamThrowsIOExceptionAfterHeaders_ReturnsNetworkOutcome()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ThrowingReadStream(() => new IOException("Connection reset by peer")))
            }));

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Network);
        result.StatusCode.ShouldBeNull();
        result.Error.ShouldBe("Connection reset by peer");
    }

    [Fact]
    public async Task SendAsync_StreamThrowsHttpIOExceptionAfterHeaders_ReturnsNetworkOutcome()
    {
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ThrowingReadStream(() =>
                    new HttpIOException(HttpRequestError.ResponseEnded, "Premature end of chunked response")))
            }));

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Network);
        result.StatusCode.ShouldBeNull();
        result.Error.ShouldBe("Premature end of chunked response (ResponseEnded)");
    }

    [Fact]
    public async Task SendAsync_StreamThrowsIOExceptionAfterTimeout_ReturnsTimeoutOutcome()
    {
        var timeProvider = new FakeTimeProvider();
        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ThrowingReadStream(() =>
                {
                    timeProvider.Advance(TimeSpan.FromSeconds(11));
                    return new IOException("Aborted due to socket timeout", new OperationCanceledException());
                }))
            }));

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions { RequestTimeoutSeconds = 10, LeaseSeconds = 60 }),
            timeProvider,
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Timeout);
        result.StatusCode.ShouldBeNull();
        result.Error.ShouldBe("Request timed out.");
        result.DurationMs.ShouldBe(11_000);
    }

    [Fact]
    public async Task SendAsync_SsrfBlockedException_ReturnsBlockedOutcome()
    {
        var handler = new RecordingHandler((_, _) =>
            throw new HttpRequestException(
                "Connection blocked",
                new SsrfBlockedException("Connection blocked by SSRF policy: target resolves to a forbidden or private network address.")));

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Blocked);
        result.StatusCode.ShouldBeNull();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldContain("SSRF policy");
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 42)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 90)]
    public async Task SendAsync_RetryAfterDeltaHeader_ExtractsDelay(HttpStatusCode statusCode, int delaySeconds)
    {
        var handler = new RecordingHandler((_, _) =>
        {
            var response = new HttpResponseMessage(statusCode);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                TimeSpan.FromSeconds(delaySeconds));
            return Task.FromResult(response);
        });

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.HttpError);
        result.StatusCode.ShouldBe((int)statusCode);
        result.RetryAfterDelay.ShouldBe(TimeSpan.FromSeconds(delaySeconds));
    }

    [Fact]
    public async Task SendAsync_RetryAfterHttpDateHeader_ExtractsDelayRelativeToTimeProvider()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var handler = new RecordingHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(now.AddSeconds(75));
            return Task.FromResult(response);
        });

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            timeProvider,
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.HttpError);
        result.StatusCode.ShouldBe(429);
        result.RetryAfterDelay.ShouldBe(TimeSpan.FromSeconds(75));
    }

    [Fact]
    public async Task SendAsync_HttpError_SetsErrorStatusOnDeliverActivity()
    {
        System.Diagnostics.Activity? recorded = null;
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = s => s.Name == "HookRelay",
            Sample = (ref _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (a.OperationName == "deliver")
                {
                    recorded = a;
                }
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        var handler = new RecordingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.HttpError);
        recorded.ShouldNotBeNull();
        recorded.Status.ShouldBe(System.Diagnostics.ActivityStatusCode.Error);
        recorded.GetTagItem("hookrelay.delivery.outcome").ShouldBe("http_error");
    }

    [Fact]
    public async Task SendAsync_CancelledByCaller_SetsCancelledOutcomeAndErrorStatusOnDeliverActivity()
    {
        System.Diagnostics.Activity? recorded = null;
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = s => s.Name == "HookRelay",
            Sample = (ref _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (a.OperationName == "deliver")
                {
                    recorded = a;
                }
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        using var cts = new CancellationTokenSource();
        var handler = new RecordingHandler(async (_, ct) =>
        {
            await cts.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            new FakeTimeProvider(),
            NullLogger<WebhookSender>.Instance);

        await Should.ThrowAsync<OperationCanceledException>(() =>
            sender.SendAsync(CreateClaimedDelivery(), cts.Token));

        recorded.ShouldNotBeNull();
        recorded.Status.ShouldBe(System.Diagnostics.ActivityStatusCode.Error);
        recorded.GetTagItem("hookrelay.delivery.outcome").ShouldBe("cancelled");
    }

    private sealed class AdvancingReadStream(
        FakeTimeProvider timeProvider,
        TimeSpan readDelay,
        byte[] payload) : Stream
    {
        private int _offset;
        private bool _delayed;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => payload.Length;

        public override long Position
        {
            get => _offset;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadCore(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(ReadCore(buffer.Span));

        private int ReadCore(Span<byte> destination)
        {
            if (!_delayed)
            {
                _delayed = true;
                timeProvider.Advance(readDelay);
            }

            var remaining = payload.Length - _offset;
            if (remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(destination.Length, remaining);
            payload.AsSpan(_offset, toCopy).CopyTo(destination);
            _offset += toCopy;
            return toCopy;
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task SendAsync_ElapsedTimeDuringRequestAndBodyRead_RecordsRoundedDurationMs()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 5, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var handler = new RecordingHandler((_, _) =>
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(125));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new AdvancingReadStream(
                    timeProvider,
                    TimeSpan.FromMilliseconds(75.6),
                    Encoding.UTF8.GetBytes("ok")))
            });
        });

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            timeProvider,
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        result.Outcome.ShouldBe(DeliveryOutcomeKind.Success);
        result.StartedAt.ShouldBe(now);
        result.DurationMs.ShouldBe(201);
        result.ResponseSnippet.ShouldBe("ok");
    }

    [Theory]
    [InlineData("http_error", 340)]
    [InlineData("network", 85)]
    [InlineData("blocked", 15)]
    public async Task SendAsync_FailureOutcomes_RecordElapsedDurationMs(string scenario, int elapsedMs)
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 5, 0, TimeSpan.Zero));
        var handler = new RecordingHandler((_, _) =>
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(elapsedMs));

            return scenario switch
            {
                "http_error" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)),
                "network" => throw new HttpRequestException("Connection refused"),
                "blocked" => throw new HttpRequestException(
                    "Blocked",
                    new SsrfBlockedException("Blocked by SSRF")),
                _ => throw new InvalidOperationException($"Unknown scenario {scenario}")
            };
        });

        var sender = new WebhookSender(
            new StubHttpClientFactory(handler),
            Options.Create(new DeliveryOptions()),
            timeProvider,
            NullLogger<WebhookSender>.Instance);

        var result = await sender.SendAsync(CreateClaimedDelivery());

        var expectedOutcome = scenario switch
        {
            "http_error" => DeliveryOutcomeKind.HttpError,
            "network" => DeliveryOutcomeKind.Network,
            "blocked" => DeliveryOutcomeKind.Blocked,
            _ => throw new InvalidOperationException($"Unknown scenario {scenario}")
        };

        result.Outcome.ShouldBe(expectedOutcome);
        result.DurationMs.ShouldBe(elapsedMs);
    }
}
