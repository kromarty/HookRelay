using System.Diagnostics;
using System.Diagnostics.Metrics;
using HookRelay.Infrastructure.Deliveries;

namespace HookRelay.Infrastructure.Observability;

public static class HookRelayTelemetry
{
    public const string MeterName = "HookRelay";
    public const string ActivitySourceName = "HookRelay";

    public static readonly double[] AttemptDurationBucketBoundaries =
        [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1.0, 2.5, 5.0, 10.0, 30.0, 60.0];

    public static readonly double[] DeliveryLagBucketBoundaries =
        [0.01, 0.05, 0.1, 0.25, 0.5, 1.0, 2.5, 5.0, 10.0, 30.0, 60.0, 300.0, 900.0, 3600.0];

    public static readonly int[] ClaimBatchSizeBucketBoundaries =
        [1, 2, 5, 10, 25, 50, 100, 250, 500];

    public static readonly Meter Meter = new(MeterName);
    public static readonly ActivitySource ActivitySource = new(ActivitySourceName);

    public static Activity? StartDeliveryActivity(string? traceparent, int attemptCount)
    {
        Activity? activity;
        if (!string.IsNullOrWhiteSpace(traceparent) &&
            ActivityContext.TryParse(traceparent, null, out var parentContext))
        {
            activity = ActivitySource.StartActivity(
                "deliver",
                ActivityKind.Internal,
                parentContext,
                links: [new ActivityLink(parentContext)]);
        }
        else
        {
            activity = ActivitySource.StartActivity("deliver", ActivityKind.Internal);
        }

        activity?.SetTag("hookrelay.delivery.attempt", attemptCount);
        return activity;
    }

    private static readonly Counter<long> _eventsIngestedCounter = Meter.CreateCounter<long>(
        "hookrelay.events.ingested",
        unit: "{events}",
        description: "Number of accepted or replayed ingested events.");

    private static readonly Counter<long> _deliveryAttemptsCounter = Meter.CreateCounter<long>(
        "hookrelay.deliveries.attempts",
        unit: "{attempts}",
        description: "Number of webhook delivery attempts by outcome and HTTP status class.");

    private static readonly Histogram<double> _deliveryAttemptDurationHistogram = Meter.CreateHistogram<double>(
        "hookrelay.delivery.attempt.duration",
        unit: "s",
        description: "Duration of webhook delivery attempts in seconds.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = AttemptDurationBucketBoundaries
        });

    private static readonly Histogram<double> _deliveryLagHistogram = Meter.CreateHistogram<double>(
        "hookrelay.delivery.lag",
        unit: "s",
        description: "Delay between scheduled next_attempt_at and claim time in seconds for pending deliveries.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = DeliveryLagBucketBoundaries
        });

    private static readonly Counter<long> _deliveriesFailedCounter = Meter.CreateCounter<long>(
        "hookrelay.deliveries.failed",
        unit: "{deliveries}",
        description: "Number of deliveries that moved to failed (dead-letter).");

    private static readonly Counter<long> _circuitOpenedCounter = Meter.CreateCounter<long>(
        "hookrelay.endpoints.circuit_opened",
        unit: "{endpoints}",
        description: "Number of times an endpoint transitioned to or re-opened circuit_open.");

    private static readonly Histogram<int> _claimBatchSizeHistogram = Meter.CreateHistogram<int>(
        "hookrelay.claim.batch_size",
        unit: "{deliveries}",
        description: "Number of deliveries claimed in a batch.",
        advice: new InstrumentAdvice<int>
        {
            HistogramBucketBoundaries = ClaimBatchSizeBucketBoundaries
        });

    private static readonly Counter<long> _leaseLostCounter = Meter.CreateCounter<long>(
        "hookrelay.lease.lost",
        unit: "{leases}",
        description: "Number of delivery result writes discarded due to a lost lease.");

    public static void RecordEventIngested(bool replayed)
    {
        var tags = new TagList
        {
            { "result", replayed ? "replayed" : "created" }
        };
        _eventsIngestedCounter.Add(1, tags);
    }

    public static void RecordDeliveryAttempt(DeliveryOutcomeKind outcome, int? statusCode, int durationMs)
    {
        var outcomeTag = FormatOutcome(outcome);
        var statusClassTag = FormatStatusClass(statusCode);

        var attemptTags = new TagList
        {
            { "outcome", outcomeTag },
            { "status_class", statusClassTag }
        };
        _deliveryAttemptsCounter.Add(1, attemptTags);

        var durationTags = new TagList
        {
            { "outcome", outcomeTag }
        };
        _deliveryAttemptDurationHistogram.Record(Math.Max(0.0, durationMs / 1000.0), durationTags);
    }

    public static void RecordDeliveryLag(TimeSpan lag)
    {
        _deliveryLagHistogram.Record(Math.Max(0.0, lag.TotalSeconds));
    }

    public static void RecordDeliveriesFailed(long count = 1)
    {
        if (count > 0)
        {
            _deliveriesFailedCounter.Add(count);
        }
    }

    public static void RecordCircuitOpened()
    {
        _circuitOpenedCounter.Add(1);
    }

    public static void RecordClaimBatchSize(int count)
    {
        if (count > 0)
        {
            _claimBatchSizeHistogram.Record(count);
        }
    }

    public static void RecordLeaseLost()
    {
        _leaseLostCounter.Add(1);
    }

    public static string FormatOutcome(DeliveryOutcomeKind outcome) => outcome switch
    {
        DeliveryOutcomeKind.Success => "success",
        DeliveryOutcomeKind.HttpError => "http_error",
        DeliveryOutcomeKind.Timeout => "timeout",
        DeliveryOutcomeKind.Network => "network",
        DeliveryOutcomeKind.Blocked => "blocked",
        DeliveryOutcomeKind.InternalError => "internal_error",
        _ => "unknown"
    };

    public static string FormatStatusClass(int? statusCode) => statusCode switch
    {
        null => "none",
        >= 200 and < 300 => "2xx",
        >= 300 and < 400 => "3xx",
        >= 400 and < 500 => "4xx",
        >= 500 and < 600 => "5xx",
        _ => "other"
    };
}
