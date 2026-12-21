using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Data.Configurations;

public class AreaConfig : IEntityTypeConfiguration<Area>
{
    public void Configure(EntityTypeBuilder<Area> b)
    {
        b.ToTable("area", t =>
        {
            t.HasCheckConstraint("ck_area_prefix_format",
                @"prefix = upper(prefix) AND prefix !~ '\s'");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.Name).IsRequired().HasMaxLength(50);
        b.Property(x => x.Prefix).IsRequired().HasMaxLength(5);
        b.Property(x => x.IsActive).IsRequired();
        b.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => x.Name).IsUnique().HasDatabaseName("ux_area_name");
        b.HasIndex(x => x.Prefix).IsUnique().HasDatabaseName("ux_area_prefix");
    }
}

public class DiningTableConfig : IEntityTypeConfiguration<DiningTable>
{
    public void Configure(EntityTypeBuilder<DiningTable> b)
    {
        b.ToTable("dining_table");

        b.HasKey(x => x.Id);

        // Target of the composite FK on customer_order, which proves a table really
        // belongs to the area the order claims. Creates the required unique constraint.
        b.HasAlternateKey(x => new { x.Id, x.AreaId })
            .HasName("ux_dining_table_id_area");

        b.Property(x => x.Name).IsRequired().HasMaxLength(30);
        b.Property(x => x.IsActive).IsRequired();
        b.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => new { x.AreaId, x.Name })
            .IsUnique()
            .HasDatabaseName("ux_dining_table_area_name");

        b.HasOne(x => x.Area)
            .WithMany(a => a.DiningTables)
            .HasForeignKey(x => x.AreaId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class AreaWaiterConfig : IEntityTypeConfiguration<AreaWaiter>
{
    public void Configure(EntityTypeBuilder<AreaWaiter> b)
    {
        b.ToTable("area_waiter");

        // Composite PK provides uniqueness; no surrogate id on a pure join table.
        b.HasKey(x => new { x.AreaId, x.WaiterId });

        b.Property(x => x.WaiterId).IsRequired().HasMaxLength(450);

        // The composite PK indexes area_id first; the hottest query is
        // "which areas does this waiter see".
        b.HasIndex(x => x.WaiterId).HasDatabaseName("ix_area_waiter_waiter");

        b.HasOne(x => x.Area)
            .WithMany(a => a.AreaWaiters)
            .HasForeignKey(x => x.AreaId)
            .OnDelete(DeleteBehavior.Cascade);

        // Cascade is correct here even though financial FKs use Restrict:
        // unassigning a waiter must never be blocked.
        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.WaiterId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class DiningTableWaiterConfig : IEntityTypeConfiguration<DiningTableWaiter>
{
    public void Configure(EntityTypeBuilder<DiningTableWaiter> b)
    {
        b.ToTable("dining_table_waiter");

        // Composite PK provides uniqueness; no surrogate id on a pure join table.
        b.HasKey(x => new { x.DiningTableId, x.WaiterId });

        b.Property(x => x.WaiterId).IsRequired().HasMaxLength(450);

        // Same reason as ix_area_waiter_waiter: the order pad asks "which tables does this
        // waiter have", and the composite PK indexes dining_table_id first.
        b.HasIndex(x => x.WaiterId).HasDatabaseName("ix_dining_table_waiter_waiter");

        b.HasOne(x => x.DiningTable)
            .WithMany(t => t.TableWaiters)
            .HasForeignKey(x => x.DiningTableId)
            .OnDelete(DeleteBehavior.Cascade);

        // Cascade for the same reason as area_waiter: unassigning must never be blocked.
        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.WaiterId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}