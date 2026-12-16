using System.ComponentModel.DataAnnotations;
using HookRelay.Core.Options;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class OptionsValidationTests
{
    [Fact]
    public void OpenTelemetryOptions_DefaultValues_AreValid()
    {
        var options = new OpenTelemetryOptions();
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeTrue();
        results.ShouldBeEmpty();
        options.EnableOtlpExporter.ShouldBeTrue();
    }

    [Theory]
    [InlineData("not-a-valid-url")]
    [InlineData("/relative/path")]
    [InlineData("ftp://localhost:4317")]
    [InlineData("")]
    public void OpenTelemetryOptions_InvalidOtlpEndpoint_FailsValidation(string endpoint)
    {
        var options = new OpenTelemetryOptions
        {
            OtlpEndpoint = endpoint
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(OpenTelemetryOptions.OtlpEndpoint)));
    }

    [Theory]
    [InlineData("http://localhost:4317")]
    [InlineData("https://otel.example.com:4318")]
    public void OpenTelemetryOptions_HttpOrHttpsOtlpEndpoint_PassesValidation(string endpoint)
    {
        var options = new OpenTelemetryOptions
        {
            OtlpEndpoint = endpoint
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeTrue();
        results.ShouldBeEmpty();
    }

    [Fact]
    public void OpenTelemetryOptions_EmptyServiceName_FailsValidation()
    {
        var options = new OpenTelemetryOptions
        {
            ServiceName = string.Empty
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(OpenTelemetryOptions.ServiceName)));
    }

    [Fact]
    public void WorkerOptions_DefaultValues_AreValid()
    {
        var options = new WorkerOptions();
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeTrue();
        results.ShouldBeEmpty();
        options.HeartbeatIntervalSeconds.ShouldBe(10);
        options.ClaimPollIntervalMilliseconds.ShouldBe(500);
        options.DatabaseReadyRetrySeconds.ShouldBe(2);
        options.ProbePollIntervalMilliseconds.ShouldBe(5000);
        options.ShutdownDrainTimeoutSeconds.ShouldBe(30);
        options.QueueMetricsIntervalSeconds.ShouldBe(10);
        options.HealthUrl.ShouldBeNull();
    }

    [Fact]
    public void DatabaseOptions_DefaultValues_KeepAutoMigrateDisabled()
    {
        var options = new DatabaseOptions
        {
            ConnectionString = "Host=localhost;Database=hookrelay"
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeTrue();
        results.ShouldBeEmpty();
        options.AutoMigrate.ShouldBeFalse();
        options.HealthCheckTimeoutSeconds.ShouldBe(3);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(3601)]
    public void WorkerOptions_IntervalOutOfRange_FailsValidation(int intervalSeconds)
    {
        var options = new WorkerOptions
        {
            HeartbeatIntervalSeconds = intervalSeconds
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(WorkerOptions.HeartbeatIntervalSeconds)));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(0)]
    [InlineData(60_001)]
    public void WorkerOptions_ClaimPollIntervalOutOfRange_FailsValidation(int pollIntervalMs)
    {
        var options = new WorkerOptions
        {
            ClaimPollIntervalMilliseconds = pollIntervalMs
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(WorkerOptions.ClaimPollIntervalMilliseconds)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public void WorkerOptions_DatabaseReadyRetryOutOfRange_FailsValidation(int retrySeconds)
    {
        var options = new WorkerOptions
        {
            DatabaseReadyRetrySeconds = retrySeconds
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(WorkerOptions.DatabaseReadyRetrySeconds)));
    }

    [Fact]
    public void DatabaseOptions_EmptyConnectionString_FailsValidation()
    {
        var options = new DatabaseOptions();
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(DatabaseOptions.ConnectionString)));
    }

    [Fact]
    public void AdminOptions_EmptyApiKey_FailsValidation()
    {
        var options = new AdminOptions();
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(AdminOptions.ApiKey)));
    }

    [Fact]
    public void DeliveryOptions_DefaultValues_AreValid()
    {
        var options = new DeliveryOptions();
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeTrue();
        results.ShouldBeEmpty();
        options.RequestTimeoutSeconds.ShouldBe(10);
        options.MaxAttempts.ShouldBe(8);
        options.BackoffBaseSeconds.ShouldBe(5.0);
        options.BackoffFactor.ShouldBe(3.0);
        options.BackoffCapSeconds.ShouldBe(3600.0);
        options.BackoffJitter.ShouldBe(0.2);
        options.LeaseSeconds.ShouldBe(60);
        options.ClaimBatchSize.ShouldBe(50);
        options.SenderConcurrency.ShouldBe(32);
        options.ResponseSnippetBytes.ShouldBe(1024);
        options.MaxPayloadBytes.ShouldBe(262_144);
        options.AllowHttp.ShouldBeFalse();
        options.AllowPrivateNetworks.ShouldBeFalse();
        options.MaxBulkReplayCount.ShouldBe(1000);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(100_000, true)]
    [InlineData(100_001, false)]
    public void DeliveryOptions_MaxBulkReplayCountBounds_ValidatedCorrectly(int maxCount, bool expectedValid)
    {
        var options = new DeliveryOptions
        {
            MaxBulkReplayCount = maxCount
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBe(expectedValid);
    }

    [Fact]
    public void DeliveryOptions_LeaseNotGreaterThanTimeout_FailsValidation()
    {
        var options = new DeliveryOptions
        {
            RequestTimeoutSeconds = 30,
            LeaseSeconds = 30
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(DeliveryOptions.LeaseSeconds)));
    }

    [Fact]
    public void DeliveryOptions_FractionalFastBackoff_PassesValidation()
    {
        var options = new DeliveryOptions
        {
            BackoffBaseSeconds = 0.05,
            BackoffCapSeconds = 0.5
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeTrue();
        results.ShouldBeEmpty();
    }

    [Fact]
    public void DeliveryOptions_BackoffCapLessThanBase_FailsValidation()
    {
        var options = new DeliveryOptions
        {
            BackoffBaseSeconds = 10.0,
            BackoffCapSeconds = 5.0
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(DeliveryOptions.BackoffCapSeconds)));
    }

    [Theory]
    [InlineData(63, false)]
    [InlineData(64, true)]
    [InlineData(1024, true)]
    [InlineData(1025, false)]
    public void DeliveryOptions_ResponseSnippetBytesBounds_ValidatedAgainst1024Limit(int snippetBytes, bool expectedValid)
    {
        var options = new DeliveryOptions
        {
            ResponseSnippetBytes = snippetBytes
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBe(expectedValid);
    }

    [Fact]
    public void CircuitOptions_DefaultValues_AreValid()
    {
        var options = new CircuitOptions();
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeTrue();
        results.ShouldBeEmpty();
        options.FailureThreshold.ShouldBe(10);
        options.CooldownSeconds.ShouldBe(300);
        options.MaxCooldownSeconds.ShouldBe(3600);
        options.MaxTripsBeforeDisable.ShouldBe(5);
    }

    [Fact]
    public void CircuitOptions_MaxCooldownLessThanCooldown_FailsValidation()
    {
        var options = new CircuitOptions
        {
            CooldownSeconds = 600,
            MaxCooldownSeconds = 300
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(CircuitOptions.MaxCooldownSeconds)));
    }

    [Theory]
    [InlineData(29)]
    [InlineData(86_401)]
    public void CircuitOptions_CooldownOutOfRange_FailsValidation(int cooldownSeconds)
    {
        var options = new CircuitOptions
        {
            CooldownSeconds = cooldownSeconds,
            MaxCooldownSeconds = 3600
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(CircuitOptions.CooldownSeconds)));
    }

    [Fact]
    public void RetentionOptions_DefaultValues_AreValid()
    {
        var options = new RetentionOptions();
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeTrue();
        results.ShouldBeEmpty();
        options.Days.ShouldBe(30);
        options.BatchSize.ShouldBe(1000);
        options.IntervalMinutes.ShouldBe(60);
    }

    [Theory]
    [InlineData(49)]
    [InlineData(60_001)]
    public void WorkerOptions_ProbePollIntervalOutOfRange_FailsValidation(int intervalMs)
    {
        var options = new WorkerOptions
        {
            ProbePollIntervalMilliseconds = intervalMs
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(WorkerOptions.ProbePollIntervalMilliseconds)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public void WorkerOptions_ShutdownDrainTimeoutOutOfRange_FailsValidation(int timeoutSeconds)
    {
        var options = new WorkerOptions
        {
            ShutdownDrainTimeoutSeconds = timeoutSeconds
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(WorkerOptions.ShutdownDrainTimeoutSeconds)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3601)]
    public void WorkerOptions_QueueMetricsIntervalOutOfRange_FailsValidation(int intervalSeconds)
    {
        var options = new WorkerOptions
        {
            QueueMetricsIntervalSeconds = intervalSeconds
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(WorkerOptions.QueueMetricsIntervalSeconds)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://+:8081")]
    [InlineData("https://*:8443")]
    [InlineData("http://127.0.0.1:0")]
    public void WorkerOptions_ValidHealthUrl_PassesValidation(string? healthUrl)
    {
        var options = new WorkerOptions
        {
            HealthUrl = healthUrl
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeTrue();
        results.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    [InlineData("ftp://localhost:8081")]
    [InlineData("http://+:8081/health")]
    [InlineData("http://user:pass@localhost:8081")]
    public void WorkerOptions_InvalidHealthUrl_FailsValidation(string healthUrl)
    {
        var options = new WorkerOptions
        {
            HealthUrl = healthUrl
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(WorkerOptions.HealthUrl)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/var/hookrelay/dpkeys")]
    [InlineData("C:\\hookrelay\\dpkeys")]
    public void DataProtectionKeysOptions_ValidPaths_PassValidation(string? keysPath)
    {
        var options = new DataProtectionKeysOptions
        {
            KeysPath = keysPath
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeTrue();
        results.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("bad\0path")]
    public void DataProtectionKeysOptions_InvalidPaths_FailValidation(string keysPath)
    {
        var options = new DataProtectionKeysOptions
        {
            KeysPath = keysPath
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBeFalse();
        results.ShouldContain(r => r.MemberNames.Contains(nameof(DataProtectionKeysOptions.KeysPath)));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("/var/hookrelay/dpkeys", true)]
    public void DataProtectionKeysOptions_RequireKeysPath_ValidatesPresence(string? keysPath, bool expectedValid)
    {
        var options = new DataProtectionKeysOptions
        {
            KeysPath = keysPath,
            RequireKeysPath = true
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBe(expectedValid);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public void DatabaseOptions_HealthCheckTimeoutSecondsBounds_ValidatedCorrectly(int timeoutSeconds, bool expectedValid)
    {
        var options = new DatabaseOptions
        {
            ConnectionString = "Host=localhost;Database=hookrelay",
            HealthCheckTimeoutSeconds = timeoutSeconds
        };
        var results = new List<ValidationResult>();

        var isValid = Validator.TryValidateObject(
            options,
            new ValidationContext(options),
            results,
            validateAllProperties: true);

        isValid.ShouldBe(expectedValid);
    }
}

