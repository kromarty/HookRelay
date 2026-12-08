using HookRelay.Core.Entities;
using HookRelay.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace HookRelay.Infrastructure.Persistence.Configurations;

internal sealed class WebhookEndpointConfiguration : IEntityTypeConfiguration<WebhookEndpoint>
{
    private static readonly ValueConverter<EndpointStatus, string> _statusConverter = new(
        status => ToDatabaseValue(status),
        value => FromDatabaseValue(value));

    public void Configure(EntityTypeBuilder<WebhookEndpoint> builder)
    {
        builder.ToTable("endpoints");

        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();

        builder.Ignore(e => e.Url);

        builder.Property(e => e.TargetUri)
            .HasColumnName("url")
            .HasMaxLength(EndpointUrlValidator.MaxUrlLength)
            .HasConversion(
                uri => uri.OriginalString,
                value => new Uri(value, UriKind.Absolute))
            .IsRequired();

        builder.Property(e => e.Description)
            .HasMaxLength(500);

        builder.Property(e => e.EventTypes)
            .HasColumnType("text[]")
            .IsRequired();

        builder.Property(e => e.SecretProtected)
            .IsRequired();

        builder.Property(e => e.Status)
            .HasMaxLength(32)
            .HasConversion(_statusConverter)
            .IsRequired();

        builder.Property(e => e.MaxConcurrency)
            .IsRequired();

        builder.Property(e => e.ConsecutiveFailures)
            .IsRequired();

        builder.Property(e => e.CircuitTrips)
            .IsRequired();

        builder.Property(e => e.DisabledReason)
            .HasMaxLength(200);

        builder.Property(e => e.CreatedAt)
            .IsRequired();

        builder.Property(e => e.UpdatedAt)
            .IsRequired();

        builder.HasOne(e => e.Tenant)
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(e => new { e.TenantId, e.Id })
            .HasDatabaseName("ix_endpoints_tenant_created")
            .IsDescending(false, true);

        builder.HasIndex(e => e.CircuitOpenUntil)
            .HasDatabaseName("ix_endpoints_circuit_open")
            .HasFilter("status = 'circuit_open' AND deleted_at IS NULL");
    }

    private static string ToDatabaseValue(EndpointStatus status) => status switch
    {
        EndpointStatus.Active => "active",
        EndpointStatus.CircuitOpen => "circuit_open",
        EndpointStatus.Disabled => "disabled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported endpoint status.")
    };

    private static EndpointStatus FromDatabaseValue(string value) => value switch
    {
        "active" => EndpointStatus.Active,
        "circuit_open" => EndpointStatus.CircuitOpen,
        "disabled" => EndpointStatus.Disabled,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported endpoint status value.")
    };
}

