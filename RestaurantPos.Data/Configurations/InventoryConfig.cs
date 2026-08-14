using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Conversions;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Data.Configurations;

public class InventoryItemConfig : IEntityTypeConfiguration<InventoryItem>
{
    public void Configure(EntityTypeBuilder<InventoryItem> b)
    {
        b.ToTable("inventory_item", t =>
        {
            t.HasCheckConstraint("ck_inventory_unit_preset", EnumSql.In<UnitPreset>("unit_preset"));

            t.HasCheckConstraint("ck_inventory_units_positive", "units_per_purchase > 0");

            t.HasCheckConstraint("ck_inventory_thresholds_non_negative", """
                (reorder_threshold_base IS NULL OR reorder_threshold_base >= 0)
                AND (kitchen_threshold_base IS NULL OR kitchen_threshold_base >= 0)
                """);

            t.HasCheckConstraint("ck_inventory_avg_cost_non_negative",
                "avg_cost_per_base_paisa >= 0");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.Name).IsRequired().HasMaxLength(120);

        b.Property(x => x.UnitPreset)
            .HasConversion(new SnakeCaseEnumConverter<UnitPreset>())
            .IsRequired().HasMaxLength(20);

        b.Property(x => x.PurchaseUnit).IsRequired().HasMaxLength(20);
        b.Property(x => x.BaseUnit).IsRequired().HasMaxLength(20);

        // Exact decimal, not floating point. Recipes need real fractions.
        b.Property(x => x.UnitsPerPurchase).IsRequired().HasPrecision(14, 3);
        b.Property(x => x.ReorderThresholdBase).HasPrecision(14, 3);
        b.Property(x => x.KitchenThresholdBase).HasPrecision(14, 3);
        b.Property(x => x.AvgCostPerBasePaisa).IsRequired().HasPrecision(14, 4).HasDefaultValue(0m);

        b.Property(x => x.IsActive).IsRequired();
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => x.Name).IsUnique().HasDatabaseName("ux_inventory_item_name");
    }
}

public class InventoryStockConfig : IEntityTypeConfiguration<InventoryStock>
{
    public void Configure(EntityTypeBuilder<InventoryStock> b)
    {
        b.ToTable("inventory_stock", t =>
        {
            t.HasCheckConstraint("ck_stock_location", EnumSql.In<StockLocation>("location"));

            // Only the kitchen may go negative. Sales are never blocked, and a negative
            // self-corrects when stock arrives. Transfers are blocked on insufficient
            // source, so a negative store balance would be a bug.
            t.HasCheckConstraint("ck_stock_store_non_negative",
                "location = 'kitchen' OR quantity_base >= 0");
        });

        b.HasKey(x => new { x.InventoryItemId, x.Location });

        b.Property(x => x.Location)
            .HasConversion(new SnakeCaseEnumConverter<StockLocation>())
            .IsRequired().HasMaxLength(10);

        b.Property(x => x.QuantityBase).IsRequired().HasPrecision(14, 3).HasDefaultValue(0m);

        b.HasOne(x => x.InventoryItem)
            .WithMany(i => i.Stock)
            .HasForeignKey(x => x.InventoryItemId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class StockMovementConfig : IEntityTypeConfiguration<StockMovement>
{
    public void Configure(EntityTypeBuilder<StockMovement> b)
    {
        b.ToTable("stock_movement", t =>
        {
            t.HasCheckConstraint("ck_movement_location", EnumSql.In<StockLocation>("location"));
            t.HasCheckConstraint("ck_movement_type", EnumSql.In<MovementType>("movement_type"));

            t.HasCheckConstraint("ck_movement_quantity_nonzero", "quantity_base <> 0");

            // Adjustment is the only type allowed either sign.
            t.HasCheckConstraint("ck_movement_sign", """
                (movement_type IN ('purchase', 'transfer_in') AND quantity_base > 0)
                OR (movement_type IN ('transfer_out', 'sale') AND quantity_base < 0)
                OR movement_type = 'adjustment'
                """);

            t.HasCheckConstraint("ck_movement_cost_shape", """
                (movement_type = 'purchase' AND total_cost_paisa IS NOT NULL AND unit_cost_paisa IS NOT NULL)
                OR (movement_type <> 'purchase' AND total_cost_paisa IS NULL AND unit_cost_paisa IS NULL)
                """);

            t.HasCheckConstraint("ck_movement_transfer_link", """
                (movement_type IN ('transfer_in', 'transfer_out') AND stock_transfer_id IS NOT NULL)
                OR (movement_type NOT IN ('transfer_in', 'transfer_out') AND stock_transfer_id IS NULL)
                """);

            // Sales only ever deduct from the kitchen, and always trace to a line.
            t.HasCheckConstraint("ck_movement_sale_link", """
                (movement_type = 'sale' AND order_item_id IS NOT NULL AND location = 'kitchen')
                OR (movement_type <> 'sale' AND order_item_id IS NULL)
                """);

            t.HasCheckConstraint("ck_movement_cost_non_negative", """
                (total_cost_paisa IS NULL OR total_cost_paisa >= 0)
                AND (unit_cost_paisa IS NULL OR unit_cost_paisa >= 0)
                """);
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.Location)
            .HasConversion(new SnakeCaseEnumConverter<StockLocation>())
            .IsRequired().HasMaxLength(10);

        b.Property(x => x.MovementType)
            .HasConversion(new SnakeCaseEnumConverter<MovementType>())
            .IsRequired().HasMaxLength(20);

        b.Property(x => x.QuantityBase).IsRequired().HasPrecision(14, 3);
        b.Property(x => x.QuantityEntered).HasPrecision(14, 3);
        b.Property(x => x.EnteredUnitSnapshot).HasMaxLength(20);
        b.Property(x => x.UnitsPerPurchaseSnapshot).HasPrecision(14, 3);
        b.Property(x => x.BalanceAfterBase).IsRequired().HasPrecision(14, 3);
        b.Property(x => x.UnitCostPaisa).HasPrecision(14, 4);
        b.Property(x => x.Notes).HasMaxLength(300);
        b.Property(x => x.CreatedByUserId).IsRequired().HasMaxLength(450);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => new { x.InventoryItemId, x.CreatedAtUtc })
            .IsDescending(false, true)
            .HasDatabaseName("ix_movement_item_time");

        b.HasIndex(x => new { x.MovementType, x.CreatedAtUtc })
            .IsDescending(false, true)
            .HasDatabaseName("ix_movement_type_time");

        b.HasIndex(x => x.OrderItemId).HasDatabaseName("ix_movement_order_item");

        b.HasOne(x => x.InventoryItem)
            .WithMany()
            .HasForeignKey(x => x.InventoryItemId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.StockTransfer)
            .WithMany(t => t.Movements)
            .HasForeignKey(x => x.StockTransferId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.OrderItem)
            .WithMany()
            .HasForeignKey(x => x.OrderItemId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class StockTransferConfig : IEntityTypeConfiguration<StockTransfer>
{
    public void Configure(EntityTypeBuilder<StockTransfer> b)
    {
        b.ToTable("stock_transfer", t =>
        {
            t.HasCheckConstraint("ck_transfer_locations",
                $"{EnumSql.In<StockLocation>("from_location")} AND {EnumSql.In<StockLocation>("to_location")}");

            t.HasCheckConstraint("ck_transfer_distinct_locations", "from_location <> to_location");

            t.HasCheckConstraint("ck_transfer_quantity_positive", "quantity_base > 0");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.FromLocation)
            .HasConversion(new SnakeCaseEnumConverter<StockLocation>())
            .IsRequired().HasMaxLength(10);

        b.Property(x => x.ToLocation)
            .HasConversion(new SnakeCaseEnumConverter<StockLocation>())
            .IsRequired().HasMaxLength(10);

        b.Property(x => x.QuantityBase).IsRequired().HasPrecision(14, 3);
        b.Property(x => x.QuantityEntered).HasPrecision(14, 3);
        b.Property(x => x.EnteredUnitSnapshot).HasMaxLength(20);
        b.Property(x => x.Notes).HasMaxLength(300);
        b.Property(x => x.CreatedByUserId).IsRequired().HasMaxLength(450);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => new { x.InventoryItemId, x.CreatedAtUtc })
            .IsDescending(false, true)
            .HasDatabaseName("ix_transfer_item_time");

        b.HasOne(x => x.InventoryItem)
            .WithMany()
            .HasForeignKey(x => x.InventoryItemId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class RecipeLineConfig : IEntityTypeConfiguration<RecipeLine>
{
    public void Configure(EntityTypeBuilder<RecipeLine> b)
    {
        b.ToTable("recipe_line", t =>
        {
            t.HasCheckConstraint("ck_recipe_quantity_positive", "quantity_base > 0");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.QuantityBase).IsRequired().HasPrecision(14, 3);

        // An ingredient appears once per recipe; repeats go in quantity_base.
        b.HasIndex(x => new { x.MenuItemVariantId, x.InventoryItemId })
            .IsUnique()
            .HasDatabaseName("ux_recipe_variant_item");

        b.HasIndex(x => x.InventoryItemId).HasDatabaseName("ix_recipe_inventory_item");

        // Cascade: deleting a variant takes its recipe with it. Consistent with
        // variants being hard-deletable. Past sales are unaffected - their stock
        // movements are independent history.
        b.HasOne(x => x.MenuItemVariant)
            .WithMany(v => v.RecipeLines)
            .HasForeignKey(x => x.MenuItemVariantId)
            .OnDelete(DeleteBehavior.Cascade);

        // Restrict: an ingredient used by any recipe cannot be deleted.
        b.HasOne(x => x.InventoryItem)
            .WithMany(i => i.RecipeLines)
            .HasForeignKey(x => x.InventoryItemId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}