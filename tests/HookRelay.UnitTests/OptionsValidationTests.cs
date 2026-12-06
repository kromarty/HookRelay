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
}

