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
}

