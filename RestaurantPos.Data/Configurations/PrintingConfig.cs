using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Entities;

// Match the namespace your other configuration files use.
namespace RestaurantPos.Data.Configurations;

/// <summary>
/// Picked up by <c>ApplyConfigurationsFromAssembly</c>, same as the rest.
///
/// No explicit <c>ToTable</c>: the snake-case convention already produces
/// <c>printing_settings</c> with <c>key</c>, <c>payload</c> and <c>updated_at_utc</c>, and naming
/// it by hand here would be one more place to keep in step with the convention.
/// </summary>
public sealed class PrintingSettingsConfig : IEntityTypeConfiguration<PrintingSettingsRecord>
{
    public void Configure(EntityTypeBuilder<PrintingSettingsRecord> entity)
    {
        entity.HasKey(x => x.Key);

        entity.Property(x => x.Key).HasMaxLength(64);

        // jsonb rather than text: it costs nothing here and leaves the door open to querying
        // into the document later without a migration.
        entity.Property(x => x.Payload).HasColumnType("jsonb").IsRequired();

        entity.Property(x => x.UpdatedAtUtc).IsRequired();
    }
}