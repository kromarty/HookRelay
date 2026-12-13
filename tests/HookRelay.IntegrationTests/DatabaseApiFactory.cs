using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using HookRelay.Core.Security;
using HookRelay.Infrastructure.Observability;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace HookRelay.IntegrationTests;

public sealed class DatabaseApiFactory : WebApplicationFactory<Program>
{
    public const string AdminKey = "integration-test-admin-secret-key";

    private readonly string _connectionString;

    public DatabaseApiFactory(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    public TestLogSink LogSink { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseSetting("OpenTelemetry:EnableOtlpExporter", "false");
        builder.UseSetting("Database:ConnectionString", _connectionString);
        builder.UseSetting("Database:AutoMigrate", "true");
        builder.UseSetting("Admin:ApiKey", AdminKey);
        builder.UseSetting("Delivery:AllowHttp", "false");
        builder.UseSetting("Delivery:AllowPrivateNetworks", "false");

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHostResolver>();
            services.AddSingleton<IHostResolver, DeterministicTestHostResolver>();

            services.AddSerilog((sp, loggerConfiguration) => loggerConfiguration
                .MinimumLevel.Debug()
                .Enrich.FromLogContext()
                .Enrich.With<HookRelayLogEnricher>()
                .WriteTo.Sink(LogSink));
        });
    }

    public async Task ResetDatabaseAsync()
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var cmd = new NpgsqlCommand(
            "TRUNCATE TABLE delivery_attempts, deliveries, events, endpoints, api_keys, tenants CASCADE;",
            connection);
        await cmd.ExecuteNonQueryAsync();
    }
}

public sealed class DeterministicTestHostResolver : IHostResolver
{
    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken = default)
    {
        return host.ToLowerInvariant() switch
        {
            "loopback.internal" => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Loopback]),
            "private10.internal" => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("10.0.0.5")]),
            "private172.internal" => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("172.16.10.2")]),
            "private192.internal" => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("192.168.1.20")]),
            "metadata.internal" => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("169.254.169.254")]),
            "cgnat.internal" => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("100.64.1.1")]),
            "ipv6loopback.internal" => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.IPv6Loopback]),
            "mixed.internal" => Task.FromResult<IReadOnlyList<IPAddress>>(
                [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5")]),
            "unresolvable.invalid" => throw new SocketException((int)SocketError.HostNotFound),
            _ => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("93.184.216.34")])
        };
    }
}

public sealed class TestLogSink : ILogEventSink
{
    private readonly ConcurrentQueue<(LogEventLevel Level, string Message)> _entries = new();
    private readonly RedactingCompactJsonFormatter _jsonFormatter = new();

    public IReadOnlyCollection<string> Entries => _entries.Select(e => e.Message).ToArray();

    public IReadOnlyCollection<(LogEventLevel Level, string Message)> DetailedEntries => _entries.ToArray();

    public void Clear()
    {
        while (_entries.TryDequeue(out _))
        {
        }
    }

    public void Emit(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        logEvent.RenderMessage(writer, CultureInfo.InvariantCulture);
        var propertiesText = string.Join(
            " ",
            logEvent.Properties.Select(kvp => $"{kvp.Key}={kvp.Value}"));

        using var jsonWriter = new StringWriter(CultureInfo.InvariantCulture);
        _jsonFormatter.Format(logEvent, jsonWriter);

        _entries.Enqueue((logEvent.Level, $"{writer} | {propertiesText} | {jsonWriter}"));
    }
}
