using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.RegularExpressions;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Infrastructure.Observability;
using HookRelay.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed partial class GrafanaDashboardTests
{
    [Fact]
    public void DashboardJson_StructureAndPanels_AreValid()
    {
        var repoRoot = LocateRepositoryRoot();
        var dashboardPath = Path.Combine(repoRoot, "deploy", "grafana", "dashboards", "hookrelay-overview.json");
        File.Exists(dashboardPath).ShouldBeTrue();

        using var doc = JsonDocument.Parse(File.ReadAllText(dashboardPath));
        var root = doc.RootElement;

        root.GetProperty("uid").GetString().ShouldBe("hookrelay-overview");
        root.GetProperty("title").GetString().ShouldBe("HookRelay Overview");

        var panels = root.GetProperty("panels").EnumerateArray().ToArray();
        panels.Length.ShouldBeGreaterThanOrEqualTo(12);

        var panelIds = new HashSet<int>();
        foreach (var panel in panels)
        {
            var id = panel.GetProperty("id").GetInt32();
            panelIds.Add(id).ShouldBeTrue($"Duplicate panel id {id}.");

            panel.GetProperty("title").GetString().ShouldNotBeNullOrWhiteSpace();
            panel.GetProperty("datasource").GetProperty("uid").GetString().ShouldBe("prometheus");

            var targets = panel.GetProperty("targets").EnumerateArray().ToArray();
            targets.ShouldNotBeEmpty();
            foreach (var target in targets)
            {
                target.GetProperty("datasource").GetProperty("uid").GetString().ShouldBe("prometheus");
                target.GetProperty("expr").GetString().ShouldNotBeNullOrWhiteSpace();
            }
        }

        string[] counterStatTitles = ["Dead-Letter Deliveries", "Circuit Opens", "Lost Leases"];
        foreach (var title in counterStatTitles)
        {
            var panel = panels.Single(p => p.GetProperty("title").GetString() == title);
            panel.GetProperty("fieldConfig").GetProperty("defaults").GetProperty("decimals").GetInt32().ShouldBe(0);

            var expr = panel.GetProperty("targets")[0].GetProperty("expr").GetString()!;
            expr.ShouldNotContain("increase(");
            expr.ShouldContain("max_over_time(");
            expr.ShouldContain("unless (");
            expr.ShouldContain("offset $__range");
            expr.ShouldContain("vector(0)");
        }
    }

    [Fact]
    public void ProvisioningYaml_AndDockerComposeMounts_AreConsistent()
    {
        var repoRoot = LocateRepositoryRoot();
        var dashboardsYamlPath = Path.Combine(repoRoot, "deploy", "grafana", "provisioning", "dashboards", "hookrelay.yaml");
        var datasourcesYamlPath = Path.Combine(repoRoot, "deploy", "grafana", "provisioning", "datasources", "hookrelay-datasources.yaml");
        var composePath = Path.Combine(repoRoot, "docker-compose.yml");

        File.Exists(dashboardsYamlPath).ShouldBeTrue();
        File.Exists(datasourcesYamlPath).ShouldBeTrue();
        File.Exists(composePath).ShouldBeTrue();

        var dashboardsLines = ReadNonCommentLines(dashboardsYamlPath);
        dashboardsLines.ShouldContain(l => l.Trim() == "apiVersion: 1");
        dashboardsLines.ShouldContain(l => l.Trim() == "folder: \"HookRelay\"");
        dashboardsLines.ShouldContain(l => l.Trim() == "type: file");
        var dashboardDirLine = dashboardsLines.Single(l => l.TrimStart().StartsWith("path:", StringComparison.Ordinal));
        dashboardDirLine.TrimStart()["path:".Length..].Trim().ShouldBe("/var/lib/grafana/dashboards/hookrelay");

        var datasourcesLines = ReadNonCommentLines(datasourcesYamlPath);
        datasourcesLines.ShouldContain(l => l.Trim() == "apiVersion: 1");
        datasourcesLines.ShouldContain(l => l.Trim() == "type: prometheus");
        datasourcesLines.ShouldContain(l => l.Trim() == "uid: prometheus");

        var composeLines = ReadNonCommentLines(composePath);
        var lgtmStart = Array.FindIndex(composeLines, l => l.Trim() == "lgtm:");
        lgtmStart.ShouldBeGreaterThanOrEqualTo(0);
        var lgtmSectionEnd = Array.FindIndex(composeLines, lgtmStart + 1, l => l.StartsWith("  ", StringComparison.Ordinal) && !l.StartsWith("   ", StringComparison.Ordinal) && l.TrimEnd().EndsWith(':'));
        var lgtmLines = (lgtmSectionEnd > lgtmStart ? composeLines[lgtmStart..lgtmSectionEnd] : composeLines[lgtmStart..])
            .Select(l => l.Trim())
            .ToArray();

        lgtmLines.ShouldContain("- ./deploy/grafana/provisioning/datasources/hookrelay-datasources.yaml:/otel-lgtm/grafana/conf/provisioning/datasources/grafana-datasources.yaml:ro");
        lgtmLines.ShouldContain("- ./deploy/grafana/provisioning/dashboards/hookrelay.yaml:/otel-lgtm/grafana/conf/provisioning/dashboards/hookrelay.yaml:ro");
        lgtmLines.ShouldContain("- ./deploy/grafana/dashboards:/var/lib/grafana/dashboards/hookrelay:ro");
    }

    private static string[] ReadNonCommentLines(string path) =>
        File.ReadAllLines(path)
            .Where(l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith('#'))
            .ToArray();

    [Fact]
    public void DashboardPromQl_MetricsAndLabels_MatchTelemetryInstrumentsAndTags()
    {
        var repoRoot = LocateRepositoryRoot();
        var dashboardPath = Path.Combine(repoRoot, "deploy", "grafana", "dashboards", "hookrelay-overview.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(dashboardPath));

        var services = new ServiceCollection();
        services.AddMetrics();
        using var provider = services.BuildServiceProvider();
        var meterFactory = provider.GetRequiredService<IMeterFactory>();

        var instruments = new ConcurrentDictionary<string, Instrument>(StringComparer.Ordinal);
        var emittedTagsByInstrument = new ConcurrentDictionary<string, ConcurrentBag<KeyValuePair<string, string?>>>(StringComparer.Ordinal);

        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == HookRelayTelemetry.MeterName
                    && (ReferenceEquals(instrument.Meter, HookRelayTelemetry.Meter)
                        || instrument.Meter.Scope == meterFactory))
                {
                    instruments[instrument.Name] = instrument;
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };

        void CaptureTags(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var bag = emittedTagsByInstrument.GetOrAdd(instrument.Name, _ => []);
            foreach (var tag in tags)
            {
                bag.Add(new KeyValuePair<string, string?>(tag.Key, tag.Value?.ToString()));
            }
        }

        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => CaptureTags(instrument, tags));
        listener.SetMeasurementEventCallback<int>((instrument, _, tags, _) => CaptureTags(instrument, tags));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => CaptureTags(instrument, tags));
        listener.Start();

        var snapshot = new QueueMetricsSnapshot(TimeProvider.System);
        var workerOptions = Options.Create(new WorkerOptions());
        var schemaWaiter = new DatabaseSchemaWaiter(
            provider.GetRequiredService<IServiceScopeFactory>(),
            workerOptions,
            TimeProvider.System,
            NullLogger<DatabaseSchemaWaiter>.Instance);

        using var queueMetricsWorker = new QueueMetricsWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            schemaWaiter,
            snapshot,
            meterFactory,
            workerOptions,
            TimeProvider.System,
            NullLogger<QueueMetricsWorker>.Instance);

        // Exercise instruments to collect both static definitions and emitted tag keys/values.
        HookRelayTelemetry.RecordEventIngested(replayed: false);
        HookRelayTelemetry.RecordEventIngested(replayed: true);
        HookRelayTelemetry.RecordDeliveryAttempt(DeliveryOutcomeKind.Success, 200, 10);
        HookRelayTelemetry.RecordDeliveryAttempt(DeliveryOutcomeKind.HttpError, 500, 10);
        HookRelayTelemetry.RecordDeliveryAttempt(DeliveryOutcomeKind.Timeout, null, 10);
        HookRelayTelemetry.RecordDeliveryAttempt(DeliveryOutcomeKind.Network, null, 10);
        HookRelayTelemetry.RecordDeliveryAttempt(DeliveryOutcomeKind.Blocked, null, 10);
        HookRelayTelemetry.RecordDeliveryAttempt(DeliveryOutcomeKind.InternalError, null, 10);
        HookRelayTelemetry.RecordDeliveryLag(TimeSpan.FromMilliseconds(50));
        HookRelayTelemetry.RecordDeliveriesFailed(1);
        HookRelayTelemetry.RecordCircuitOpened();
        HookRelayTelemetry.RecordClaimBatchSize(1);
        HookRelayTelemetry.RecordLeaseLost();
        snapshot.Update(1, 1, 1, 1, TimeSpan.FromMinutes(1));
        listener.RecordObservableInstruments();

        var promMetricToOtelInstrument = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var instrument in instruments.Values)
        {
            var baseName = ToPrometheusBaseName(instrument);
            var typeName = instrument.GetType().Name;
            if (typeName.StartsWith("Counter`", StringComparison.Ordinal))
            {
                promMetricToOtelInstrument[$"{baseName}_total"] = instrument.Name;
            }
            else if (typeName.StartsWith("Histogram`", StringComparison.Ordinal))
            {
                promMetricToOtelInstrument[$"{baseName}_bucket"] = instrument.Name;
                promMetricToOtelInstrument[$"{baseName}_sum"] = instrument.Name;
                promMetricToOtelInstrument[$"{baseName}_count"] = instrument.Name;
            }
            else
            {
                promMetricToOtelInstrument[baseName] = instrument.Name;
            }
        }

        var expressions = doc.RootElement
            .GetProperty("panels")
            .EnumerateArray()
            .SelectMany(p => p.GetProperty("targets").EnumerateArray())
            .Select(t => t.GetProperty("expr").GetString()!)
            .ToArray();

        var referencedMetrics = new HashSet<string>(StringComparer.Ordinal);
        foreach (var expr in expressions)
        {
            foreach (Match metricMatch in PromMetricTokenRegex().Matches(expr))
            {
                var promMetric = metricMatch.Value;
                referencedMetrics.Add(promMetric);
                promMetricToOtelInstrument.ContainsKey(promMetric).ShouldBeTrue(
                    $"Dashboard PromQL metric '{promMetric}' does not match any runtime HookRelay instrument.");
            }

            foreach (Match selectorMatch in MetricSelectorRegex().Matches(expr))
            {
                var promMetric = selectorMatch.Groups[1].Value;
                var otelName = promMetricToOtelInstrument[promMetric];
                var emitted = emittedTagsByInstrument.TryGetValue(otelName, out var bag)
                    ? bag.ToArray()
                    : [];

                var labelBody = selectorMatch.Groups[2].Value;
                foreach (Match labelMatch in LabelMatcherRegex().Matches(labelBody))
                {
                    var key = labelMatch.Groups[1].Value;
                    var value = labelMatch.Groups[2].Value;
                    emitted.ShouldContain(
                        kv => kv.Key == key && kv.Value == value,
                        $"Dashboard selector {promMetric}{{{key}=\"{value}\"}} does not match emitted tags for '{otelName}'.");
                }
            }

            foreach (Match byMatch in ByClauseRegex().Matches(expr))
            {
                var labels = byMatch.Groups[1].Value
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var metricsInExpr = PromMetricTokenRegex().Matches(expr).Select(m => m.Value).Distinct().ToArray();
                metricsInExpr.ShouldNotBeEmpty();

                foreach (var label in labels)
                {
                    if (label == "le")
                    {
                        continue;
                    }

                    var matchedAnyMetric = metricsInExpr.Any(pm =>
                    {
                        var otelName = promMetricToOtelInstrument[pm];
                        return emittedTagsByInstrument.TryGetValue(otelName, out var bag)
                            && bag.Any(kv => kv.Key == label);
                    });

                    matchedAnyMetric.ShouldBeTrue(
                        $"Dashboard grouping label '{label}' in '{expr}' was not emitted by any referenced HookRelay instrument.");
                }
            }
        }

        referencedMetrics.ShouldNotBeEmpty();
    }

    private static string ToPrometheusBaseName(Instrument instrument)
    {
        var snake = instrument.Name.Replace('.', '_');
        if (instrument.Unit == "s" && !snake.EndsWith("_seconds", StringComparison.Ordinal))
        {
            snake += "_seconds";
        }

        return snake;
    }

    private static string LocateRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HookRelay.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
            ?? throw new DirectoryNotFoundException("Could not locate repository root containing HookRelay.slnx.");
    }

    [GeneratedRegex(@"\bhookrelay_[a-z0-9_]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex PromMetricTokenRegex();

    [GeneratedRegex(@"\b(hookrelay_[a-z0-9_]+)\{([^}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex MetricSelectorRegex();

    [GeneratedRegex(@"([a-z0-9_]+)\s*!?=\s*""([^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex LabelMatcherRegex();

    [GeneratedRegex(@"\bby\s*\(([^)]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex ByClauseRegex();
}

