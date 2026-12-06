using HookRelay.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HookRelay.Infrastructure.Persistence.Configurations;

internal sealed class ApiKeyConfiguration : IEntityTypeConfiguration<ApiKey>
{
    public void Configure(EntityTypeBuilder<ApiKey> builder)
    {
        builder.ToTable("api_keys");

        builder.HasKey(k => k.Id);
        builder.Property(k => k.Id).ValueGeneratedNever();

        builder.Property(k => k.Name)
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(k => k.KeyPrefix)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(k => k.KeyHash)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(k => k.CreatedAt)
            .IsRequired();

        builder.HasOne(k => k.Tenant)
            .WithMany()
            .HasForeignKey(k => k.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(k => k.KeyHash)
            .HasDatabaseName("ux_api_keys_key_hash")
            .IsUnique();

        builder.HasIndex(k => new { k.TenantId, k.Id })
            .HasDatabaseName("ix_api_keys_tenant_created")
            .IsDescending(false, true);
    }
}

