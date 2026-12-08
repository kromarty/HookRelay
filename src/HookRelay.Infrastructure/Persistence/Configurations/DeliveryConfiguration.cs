using HookRelay.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace HookRelay.Infrastructure.Persistence.Configurations;

internal sealed class DeliveryConfiguration : IEntityTypeConfiguration<Delivery>
{
    private static readonly ValueConverter<DeliveryStatus, string> _statusConverter = new(
        status => ToDatabaseValue(status),
        value => FromDatabaseValue(value));

    public void Configure(EntityTypeBuilder<Delivery> builder)
    {
        builder.ToTable("deliveries");

        builder.HasKey(d => d.Id);
        builder.Property(d => d.Id).ValueGeneratedNever();

        builder.Property(d => d.Status)
            .HasMaxLength(32)
            .HasConversion(_statusConverter)
            .IsRequired();

        builder.Property(d => d.AttemptCount)
            .IsRequired();

        builder.Property(d => d.LockedBy)
            .HasMaxLength(128);

        builder.Property(d => d.LastError)
            .HasMaxLength(500);

        builder.Property(d => d.CreatedAt)
            .IsRequired();

        builder.HasOne(d => d.Tenant)
            .WithMany()
            .HasForeignKey(d => d.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(d => d.Event)
            .WithMany()
            .HasForeignKey(d => d.EventId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(d => d.Endpoint)
            .WithMany()
            .HasForeignKey(d => d.EndpointId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Delivery>()
            .WithMany()
            .HasForeignKey(d => d.ReplayOf)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(d => d.NextAttemptAt)
            .HasDatabaseName("ix_deliveries_due")
            .HasFilter("status IN ('pending','in_flight')");

        builder.HasIndex(d => new { d.EndpointId, d.NextAttemptAt })
            .HasDatabaseName("ix_deliveries_endpoint_due")
            .HasFilter("status IN ('pending','in_flight')");

        builder.HasIndex(d => d.LockedUntil)
            .HasDatabaseName("ix_deliveries_inflight_lease")
            .HasFilter("status = 'in_flight'");

        builder.HasIndex(d => new { d.TenantId, d.Id })
            .HasDatabaseName("ix_deliveries_tenant_created")
            .IsDescending(false, true);

        builder.HasIndex(d => new { d.EndpointId, d.Id })
            .HasDatabaseName("ix_deliveries_endpoint")
            .IsDescending(false, true);

        builder.HasIndex(d => new { d.CreatedAt, d.Id })
            .HasDatabaseName("ix_deliveries_retention")
            .HasFilter("status IN ('succeeded','failed')");
    }

    private static string ToDatabaseValue(DeliveryStatus status) => status switch
    {
        DeliveryStatus.Pending => "pending",
        DeliveryStatus.InFlight => "in_flight",
        DeliveryStatus.Succeeded => "succeeded",
        DeliveryStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported delivery status.")
    };

    private static DeliveryStatus FromDatabaseValue(string value) => value switch
    {
        "pending" => DeliveryStatus.Pending,
        "in_flight" => DeliveryStatus.InFlight,
        "succeeded" => DeliveryStatus.Succeeded,
        "failed" => DeliveryStatus.Failed,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported delivery status value.")
    };
}

