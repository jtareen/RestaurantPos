using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Data.Configurations;

public class MenuCategoryConfig : IEntityTypeConfiguration<MenuCategory>
{
    public void Configure(EntityTypeBuilder<MenuCategory> b)
    {
        b.ToTable("menu_category");

        b.HasKey(x => x.Id);

        b.Property(x => x.NameEng).IsRequired().HasMaxLength(80);
        b.Property(x => x.NameUr).HasMaxLength(80);
        b.Property(x => x.IsActive).IsRequired();
        b.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => x.NameEng).IsUnique().HasDatabaseName("ux_menu_category_name_eng");
    }
}

public class MenuItemConfig : IEntityTypeConfiguration<MenuItem>
{
    public void Configure(EntityTypeBuilder<MenuItem> b)
    {
        b.ToTable("menu_item");

        b.HasKey(x => x.Id);

        b.Property(x => x.NameEng).IsRequired().HasMaxLength(120);
        b.Property(x => x.NameUr).HasMaxLength(120);
        b.Property(x => x.ImagePath).HasMaxLength(255);
        b.Property(x => x.IsActive).IsRequired();
        b.Property(x => x.IsAvailable).IsRequired();
        // Defaulted true in the database as well as the CLR, so the migration marks every
        // existing item kitchen-made. The safe direction: a drink wrongly printed wastes a
        // slip, a dish wrongly not printed is a missing meal.
        b.Property(x => x.SendsToKitchen).IsRequired().HasDefaultValue(true);
        b.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        // The same dish name may legitimately appear in two categories, not twice in one.
        b.HasIndex(x => new { x.MenuCategoryId, x.NameEng })
            .IsUnique()
            .HasDatabaseName("ux_menu_item_category_name");

        b.HasOne(x => x.MenuCategory)
            .WithMany(c => c.MenuItems)
            .HasForeignKey(x => x.MenuCategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        // Nullable: no kitchen is the default kitchen. Restrict is the database-level backstop
        // for "a kitchen in use cannot be deleted"; the service names the count first.
        b.HasOne(x => x.KitchenStation)
            .WithMany(k => k.MenuItems)
            .HasForeignKey(x => x.KitchenStationId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class KitchenStationConfig : IEntityTypeConfiguration<KitchenStation>
{
    public void Configure(EntityTypeBuilder<KitchenStation> b)
    {
        b.ToTable("kitchen_station", t =>
            t.HasCheckConstraint("ck_kitchen_station_name", "length(trim(name)) > 0"));

        b.HasKey(x => x.Id);

        b.Property(x => x.Name).IsRequired().HasMaxLength(40);
        b.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        // Case-insensitivity is pre-checked in the service with ILike, as order stages do.
        b.HasIndex(x => x.Name).IsUnique().HasDatabaseName("ux_kitchen_station_name");
    }
}

public class MenuItemVariantConfig : IEntityTypeConfiguration<MenuItemVariant>
{
    public void Configure(EntityTypeBuilder<MenuItemVariant> b)
    {
        b.ToTable("menu_item_variant", t =>
        {
            t.HasCheckConstraint("ck_variant_price_non_negative", "price_paisa >= 0");

            // Upper-case only, so the plain unique index below is already case-insensitive.
            t.HasCheckConstraint("ck_variant_code", "code IS NULL OR code ~ '^[A-Z0-9]{1,8}$'");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.NameEng).IsRequired().HasMaxLength(60);
        b.Property(x => x.NameUr).HasMaxLength(60);
        b.Property(x => x.PricePaisa).IsRequired();
        b.Property(x => x.IsDefault).IsRequired().HasDefaultValue(false);
        b.Property(x => x.IsAvailable).IsRequired();
        b.Property(x => x.Code).HasMaxLength(8);

        b.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => x.Code).IsUnique().HasDatabaseName("ux_variant_code");

        b.HasIndex(x => new { x.MenuItemId, x.NameEng })
            .IsUnique()
            .HasDatabaseName("ux_variant_item_name");

        // Exactly one default per item.
        b.HasIndex(x => x.MenuItemId)
            .IsUnique()
            .HasFilter("is_default")
            .HasDatabaseName("ux_variant_default_per_item");

        b.HasOne(x => x.MenuItem)
            .WithMany(i => i.Variants)
            .HasForeignKey(x => x.MenuItemId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class DealConfig : IEntityTypeConfiguration<Deal>
{
    public void Configure(EntityTypeBuilder<Deal> b)
    {
        b.ToTable("deal", t =>
        {
            t.HasCheckConstraint("ck_deal_price_non_negative", "price_paisa >= 0");
            t.HasCheckConstraint("ck_deal_code", "code IS NULL OR code ~ '^[A-Z0-9]{1,8}$'");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.NameEng).IsRequired().HasMaxLength(120);
        b.Property(x => x.NameUr).HasMaxLength(120);
        b.Property(x => x.Description).HasMaxLength(500);
        b.Property(x => x.PricePaisa).IsRequired();
        b.Property(x => x.ImagePath).HasMaxLength(255);
        b.Property(x => x.IsAvailable).IsRequired();
        b.Property(x => x.Code).HasMaxLength(8);
        b.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => x.NameEng).IsUnique().HasDatabaseName("ux_deal_name_eng");

        // Unique within deals here; uniqueness against variant codes is checked by the services.
        b.HasIndex(x => x.Code).IsUnique().HasDatabaseName("ux_deal_code");
    }
}

public class DealItemConfig : IEntityTypeConfiguration<DealItem>
{
    public void Configure(EntityTypeBuilder<DealItem> b)
    {
        b.ToTable("deal_item", t =>
        {
            t.HasCheckConstraint("ck_deal_item_quantity_positive", "quantity > 0");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.Quantity).IsRequired().HasDefaultValue(1);

        // A variant appears once per deal; repeats go in quantity.
        b.HasIndex(x => new { x.DealId, x.MenuItemVariantId })
            .IsUnique()
            .HasDatabaseName("ux_deal_item_deal_variant");

        b.HasOne(x => x.Deal)
            .WithMany(d => d.DealItems)
            .HasForeignKey(x => x.DealId)
            .OnDelete(DeleteBehavior.Cascade);

        // Restrict is the database-level enforcement of the variant deletion gate:
        // a variant inside any deal cannot be deleted until removed from that deal.
        b.HasOne(x => x.MenuItemVariant)
            .WithMany(v => v.DealItems)
            .HasForeignKey(x => x.MenuItemVariantId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}