using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Data.Configurations;

/// <summary>
/// Picked up by <c>ApplyConfigurationsFromAssembly</c>, same as the rest. No explicit
/// <c>ToTable</c>: the snake-case convention produces <c>backup_settings</c> and
/// <c>backup_history</c> from the DbSet names.
/// </summary>
public sealed class BackupSettingsConfig : IEntityTypeConfiguration<BackupSettingsRecord>
{
    public void Configure(EntityTypeBuilder<BackupSettingsRecord> entity)
    {
        entity.HasKey(x => x.Key);

        entity.Property(x => x.Key).HasMaxLength(64);

        entity.Property(x => x.Payload).HasColumnType("jsonb").IsRequired();

        entity.Property(x => x.UpdatedAtUtc).IsRequired();
    }
}

public sealed class BackupHistoryConfig : IEntityTypeConfiguration<BackupHistoryEntry>
{
    public void Configure(EntityTypeBuilder<BackupHistoryEntry> entity)
    {
        entity.HasKey(x => x.Id);

        entity.Property(x => x.FileName).HasMaxLength(200).IsRequired();
        entity.Property(x => x.Trigger).HasMaxLength(32).IsRequired();
        entity.Property(x => x.MigrationId).HasMaxLength(200);
        entity.Property(x => x.AppVersion).HasMaxLength(64);
        entity.Property(x => x.Error).HasMaxLength(1000);

        entity.Property(x => x.DestinationsJson).HasColumnType("jsonb").IsRequired();

        entity.Property(x => x.CreatedAtUtc).IsRequired();

        // Every read of this table is "the newest rows", either for the status card or the list.
        entity.HasIndex(x => x.CreatedAtUtc)
            .IsDescending()
            .HasDatabaseName("ix_backup_history_created_at");
    }
}