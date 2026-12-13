using System.Diagnostics;
using HookRelay.Worker.Observability;
using OpenTelemetry;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class EmptyClaimFilterProcessorTests
{
    [Fact]
    public void OnEnd_EmptyClaimSpan_DropsSpan()
    {
        using var inner = new RecordingActivityProcessor();
        using var processor = new EmptyClaimFilterProcessor(inner);
        using var source = new ActivitySource("HookRelay.Test.EmptyClaim");
        using var listener = CreateAllSamplerListener(source.Name);

        using var activity = source.StartActivity("claim")!;
        activity.SetTag("hookrelay.claim.claimed", 0);

        processor.OnStart(activity);
        processor.OnEnd(activity);

        inner.Started.ShouldContain(activity);
        inner.Ended.ShouldBeEmpty();
    }

    [Fact]
    public void OnEnd_NonEmptyClaimSpan_ForwardsSpan()
    {
        using var inner = new RecordingActivityProcessor();
        using var processor = new EmptyClaimFilterProcessor(inner);
        using var source = new ActivitySource("HookRelay.Test.NonEmptyClaim");
        using var listener = CreateAllSamplerListener(source.Name);

        using var activity = source.StartActivity("claim")!;
        activity.SetTag("hookrelay.claim.claimed", 3);

        processor.OnStart(activity);
        processor.OnEnd(activity);

        inner.Ended.ShouldContain(activity);
    }

    [Fact]
    public void OnEnd_NonClaimSpan_ForwardsSpan()
    {
        using var inner = new RecordingActivityProcessor();
        using var processor = new EmptyClaimFilterProcessor(inner);
        using var source = new ActivitySource("HookRelay.Test.NonClaim");
        using var listener = CreateAllSamplerListener(source.Name);

        using var activity = source.StartActivity("deliver")!;
        activity.SetTag("hookrelay.claim.claimed", 0);

        processor.OnStart(activity);
        processor.OnEnd(activity);

        inner.Ended.ShouldContain(activity);
    }

    [Fact]
    public void ForceFlushAndShutdown_ForwardsToInnerProcessor()
    {
        using var inner = new RecordingActivityProcessor();
        using var processor = new EmptyClaimFilterProcessor(inner);

        processor.ForceFlush(1000).ShouldBeTrue();
        processor.Shutdown(1000).ShouldBeTrue();

        inner.FlushCalls.ShouldBe(1);
        inner.ShutdownCalls.ShouldBe(1);
    }

    private static ActivityListener CreateAllSamplerListener(string sourceName)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == sourceName,
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class RecordingActivityProcessor : BaseProcessor<Activity>
    {
        public List<Activity> Started { get; } = [];
        public List<Activity> Ended { get; } = [];
        public int FlushCalls { get; private set; }
        public int ShutdownCalls { get; private set; }

        public override void OnStart(Activity data) => Started.Add(data);
        public override void OnEnd(Activity data) => Ended.Add(data);

        protected override bool OnForceFlush(int timeoutMilliseconds)
        {
            FlushCalls++;
            return true;
        }

        protected override bool OnShutdown(int timeoutMilliseconds)
        {
            ShutdownCalls++;
            return true;
        }
    }
}

