using System.Diagnostics;
using OpenTelemetry;

namespace HookRelay.Worker.Observability;

public sealed class EmptyClaimFilterProcessor : BaseProcessor<Activity>
{
    private readonly BaseProcessor<Activity> _next;

    public EmptyClaimFilterProcessor(BaseProcessor<Activity> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    public override void OnStart(Activity data) => _next.OnStart(data);

    public override void OnEnd(Activity data)
    {
        if (string.Equals(data.OperationName, "claim", StringComparison.Ordinal)
            && Equals(data.GetTagItem("hookrelay.claim.claimed"), 0))
        {
            return;
        }

        _next.OnEnd(data);
    }

    protected override bool OnForceFlush(int timeoutMilliseconds) =>
        _next.ForceFlush(timeoutMilliseconds);

    protected override bool OnShutdown(int timeoutMilliseconds) =>
        _next.Shutdown(timeoutMilliseconds);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _next.Dispose();
        }

        base.Dispose(disposing);
    }
}

