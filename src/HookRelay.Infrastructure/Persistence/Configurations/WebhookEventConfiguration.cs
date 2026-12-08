using HookRelay.Core.Entities;
using HookRelay.Core.Matching;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HookRelay.Infrastructure.Persistence.Configurations;

internal sealed class WebhookEventConfiguration : IEntityTypeConfiguration<WebhookEvent>
{
    public void Configure(EntityTypeBuilder<WebhookEvent> builder)
    {
        builder.ToTable("events");

        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();

        builder.Property(e => e.EventType)
            .HasMaxLength(EventTypeMatcher.MaxEventTypeLength)
            .IsRequired();

        builder.Property(e => e.Payload)
            .HasColumnType("jsonb")
            .IsRequired();

        builder.Property(e => e.IdempotencyKey)
            .HasMaxLength(255);

        builder.Property(e => e.Traceparent)
            .HasMaxLength(128);

        builder.Property(e => e.CreatedAt)
            .IsRequired();

        builder.HasOne(e => e.Tenant)
            .WithMany()
            .HasForeignKey(e => e.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(e => new { e.TenantId, e.IdempotencyKey })
            .HasDatabaseName("ux_events_tenant_idempotency_key")
            .IsUnique()
            .HasFilter("idempotency_key IS NOT NULL");

        builder.HasIndex(e => new { e.TenantId, e.Id })
            .HasDatabaseName("ix_events_tenant_created")
            .IsDescending(false, true);

        builder.HasIndex(e => new { e.CreatedAt, e.Id })
            .HasDatabaseName("ix_events_created_at");
    }
}

