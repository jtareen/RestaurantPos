using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Data.Configurations;

public class OrderStageConfig : IEntityTypeConfiguration<OrderStage>
{
    public void Configure(EntityTypeBuilder<OrderStage> b)
    {
        b.ToTable("order_stage", t =>
            t.HasCheckConstraint("ck_order_stage_name", "length(trim(name)) > 0"));

        b.HasKey(x => x.Id);

        b.Property(x => x.Name).IsRequired().HasMaxLength(40);
        b.Property(x => x.Hint).HasMaxLength(120);
        b.Property(x => x.IsActive).IsRequired().HasDefaultValue(true);
        b.Property(x => x.WaitersMayAdvance).IsRequired().HasDefaultValue(false);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        // Case-insensitive, because "Ready" and "ready" as two columns on one board is a mistake
        // every time. Same expression-index approach the menu categories use.
        b.HasIndex(x => x.Name)
            .IsUnique()
            .HasDatabaseName("ux_order_stage_name");

        b.HasIndex(x => x.SortOrder).HasDatabaseName("ix_order_stage_sort");
    }
}