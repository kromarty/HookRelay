using HookRelay.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HookRelay.Infrastructure.Persistence.Configurations;

internal sealed class DeliveryAttemptConfiguration : IEntityTypeConfiguration<DeliveryAttempt>
{
    public void Configure(EntityTypeBuilder<DeliveryAttempt> builder)
    {
        builder.ToTable("delivery_attempts");

        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).ValueGeneratedNever();

        builder.Property(a => a.AttemptNo)
            .IsRequired();

        builder.Property(a => a.StartedAt)
            .IsRequired();

        builder.Property(a => a.DurationMs)
            .IsRequired();

        builder.Property(a => a.Error)
            .HasMaxLength(500);

        builder.Property(a => a.ResponseSnippet)
            .HasMaxLength(1024);

        builder.HasOne(a => a.Delivery)
            .WithMany(d => d.Attempts)
            .HasForeignKey(a => a.DeliveryId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(a => new { a.DeliveryId, a.AttemptNo })
            .HasDatabaseName("ix_delivery_attempts_delivery_attempt");
    }
}

