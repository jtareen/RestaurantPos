using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Conversions;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Data.Configurations;

public class StorageLocationConfig : IEntityTypeConfiguration<StorageLocation>
{
    public void Configure(EntityTypeBuilder<StorageLocation> b)
    {
        b.ToTable("storage_location", t =>
        {
            // Sales are never blocked, so the room they come out of has to be able to
            // go short. A store room can never be the sales point.
            t.HasCheckConstraint("ck_location_sales_point_allows_negative",
                "NOT is_sales_point OR allows_negative");
        });

        b.HasKey(x => x.Id);

        // Target of the composite FK on inventory_stock. Same trick as
        // dining_table (id, area_id): a check constraint is row-local and cannot look up
        // its parent, so the fact has to travel to it and an FK keeps the copy honest.
        b.HasAlternateKey(x => new { x.Id, x.AllowsNegative })
            .HasName("ux_storage_location_id_allows_negative");

        b.Property(x => x.Name).IsRequired().HasMaxLength(50);
        b.Property(x => x.AllowsNegative).IsRequired().HasDefaultValue(false);
        b.Property(x => x.IsSalesPoint).IsRequired().HasDefaultValue(false);
        b.Property(x => x.IsDefaultReceiving).IsRequired().HasDefaultValue(false);
        b.Property(x => x.IsActive).IsRequired();
        b.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => x.Name).IsUnique().HasDatabaseName("ux_storage_location_name");

        // Named overloads are required: three indexes share single-boolean property sets.
        b.HasIndex(x => x.IsSalesPoint, "ux_storage_location_sales_point")
            .IsUnique()
            .HasFilter("is_sales_point");

        b.HasIndex(x => x.IsDefaultReceiving, "ux_storage_location_default_receiving")
            .IsUnique()
            .HasFilter("is_default_receiving");
    }
}

public class InventoryCategoryConfig : IEntityTypeConfiguration<InventoryCategory>
{
    public void Configure(EntityTypeBuilder<InventoryCategory> b)
    {
        b.ToTable("inventory_category");

        b.HasKey(x => x.Id);

        b.Property(x => x.Name).IsRequired().HasMaxLength(80);
        b.Property(x => x.IsActive).IsRequired();
        b.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => x.Name).IsUnique().HasDatabaseName("ux_inventory_category_name");
    }
}

public class InventoryItemConfig : IEntityTypeConfiguration<InventoryItem>
{
    public void Configure(EntityTypeBuilder<InventoryItem> b)
    {
        b.ToTable("inventory_item", t =>
        {
            t.HasCheckConstraint("ck_inventory_unit_preset", EnumSql.In<UnitPreset>("unit_preset"));

            t.HasCheckConstraint("ck_inventory_units_positive", "units_per_purchase > 0");

            t.HasCheckConstraint("ck_inventory_thresholds_non_negative",
                "reorder_threshold_base IS NULL OR reorder_threshold_base >= 0");

            t.HasCheckConstraint("ck_inventory_avg_cost_non_negative",
                "avg_cost_per_base_paisa >= 0");

            t.HasCheckConstraint("ck_inventory_expiry_warning_days", "expiry_warning_days >= 0");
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
        b.Property(x => x.AvgCostPerBasePaisa).IsRequired().HasPrecision(14, 4).HasDefaultValue(0m);

        b.Property(x => x.TracksExpiry).IsRequired().HasDefaultValue(false);
        b.Property(x => x.ExpiryWarningDays).IsRequired().HasDefaultValue(7);
        b.Property(x => x.IsActive).IsRequired();
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => x.Name).IsUnique().HasDatabaseName("ux_inventory_item_name");
        b.HasIndex(x => x.InventoryCategoryId).HasDatabaseName("ix_inventory_item_category");

        // The expiry alert list starts here: only tracked items have batches worth scanning.
        b.HasIndex(x => x.Id, "ix_inventory_item_tracks_expiry").HasFilter("tracks_expiry");

        // Restrict: a category with any item is deactivated, never deleted.
        b.HasOne(x => x.InventoryCategory)
            .WithMany(c => c.Items)
            .HasForeignKey(x => x.InventoryCategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.PreferredSupplier)
            .WithMany()
            .HasForeignKey(x => x.PreferredSupplierId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class InventoryStockConfig : IEntityTypeConfiguration<InventoryStock>
{
    public void Configure(EntityTypeBuilder<InventoryStock> b)
    {
        b.ToTable("inventory_stock", t =>
        {
            // Only a service point may go negative. Sales are never blocked, and a negative
            // self-corrects when stock arrives. Every other write is blocked on insufficient
            // balance, so a negative in a store room would be a bug.
            //
            // allows_negative is a copy of the parent location's flag, held true by the
            // composite FK below. Because that FK cascades on update, turning a service point
            // back into a store room while it holds a negative balance fails right here,
            // with no service-layer guard needed.
            t.HasCheckConstraint("ck_stock_non_negative",
                "allows_negative OR quantity_base >= 0");

            t.HasCheckConstraint("ck_stock_threshold_non_negative",
                "min_threshold_base IS NULL OR min_threshold_base >= 0");
        });

        b.HasKey(x => new { x.InventoryItemId, x.StorageLocationId });

        b.Property(x => x.AllowsNegative).IsRequired();
        b.Property(x => x.QuantityBase).IsRequired().HasPrecision(14, 3).HasDefaultValue(0m);
        b.Property(x => x.MinThresholdBase).HasPrecision(14, 3);

        b.HasIndex(x => x.StorageLocationId).HasDatabaseName("ix_stock_location");

        b.HasOne(x => x.InventoryItem)
            .WithMany(i => i.Stock)
            .HasForeignKey(x => x.InventoryItemId)
            .OnDelete(DeleteBehavior.Restrict);

        // Composite FK: proves allows_negative really is this location's flag.
        // NOTE: this generates ON UPDATE NO ACTION. The migration replaces it with
        // ON UPDATE CASCADE in raw SQL — see MIGRATION-NOTES.md. Without the cascade,
        // a location's kind cannot be changed at all.
        b.HasOne(x => x.StorageLocation)
            .WithMany(l => l.Stock)
            .HasForeignKey(x => new { x.StorageLocationId, x.AllowsNegative })
            .HasPrincipalKey(l => new { l.Id, l.AllowsNegative })
            .OnDelete(DeleteBehavior.Restrict)
            .HasConstraintName("fk_inventory_stock_storage_location");
    }
}

public class StockBatchConfig : IEntityTypeConfiguration<StockBatch>
{
    public void Configure(EntityTypeBuilder<StockBatch> b)
    {
        b.ToTable("stock_batch");

        b.HasKey(x => x.Id);

        b.Property(x => x.BatchCode).HasMaxLength(40);
        b.Property(x => x.ReceivedOn).IsRequired();
        b.Property(x => x.CreatedAtUtc).IsRequired();

        // FEFO selection and the expiry alert list. Nulls last is applied in the query.
        b.HasIndex(x => new { x.InventoryItemId, x.ExpiryDate })
            .HasDatabaseName("ix_stock_batch_item_expiry");

        b.HasIndex(x => x.PurchaseLineId).HasDatabaseName("ix_stock_batch_purchase_line");

        b.HasOne(x => x.InventoryItem)
            .WithMany()
            .HasForeignKey(x => x.InventoryItemId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.PurchaseLine)
            .WithMany()
            .HasForeignKey(x => x.PurchaseLineId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class StockMovementConfig : IEntityTypeConfiguration<StockMovement>
{
    public void Configure(EntityTypeBuilder<StockMovement> b)
    {
        b.ToTable("stock_movement", t =>
        {
            t.HasCheckConstraint("ck_movement_type", EnumSql.In<MovementType>("movement_type"));

            t.HasCheckConstraint("ck_movement_reason",
                "reason IS NULL OR " + EnumSql.In<StockReason>("reason"));

            t.HasCheckConstraint("ck_movement_quantity_nonzero", "quantity_base <> 0");

            // Adjustment is the only type allowed either sign. A reversal row waives the
            // rule entirely: undoing a purchase is a negative purchase.
            t.HasCheckConstraint("ck_movement_sign", """
                reverses_movement_id IS NOT NULL
                OR (movement_type IN ('opening', 'purchase', 'transfer_in') AND quantity_base > 0)
                OR (movement_type IN ('purchase_return', 'transfer_out', 'sale', 'wastage') AND quantity_base < 0)
                OR movement_type = 'adjustment'
                """);

            // The three types that know what the stock cost must carry it. A sale may: it is
            // stamped with the item's moving average at deduction time, which is what makes cost
            // of sales — and therefore gross margin — answerable at all.
            //
            // Optional on a sale rather than required, because every sale taken before stamping
            // existed has no cost recorded and a NOT NULL rule here would refuse to apply against
            // them. The pairing still holds either way, so a half-stamped row cannot exist.
            t.HasCheckConstraint("ck_movement_cost_shape", """
                (movement_type IN ('opening', 'purchase', 'purchase_return')
                    AND total_cost_paisa IS NOT NULL AND unit_cost_paisa IS NOT NULL)
                OR (movement_type = 'sale'
                    AND (total_cost_paisa IS NULL) = (unit_cost_paisa IS NULL))
                OR (movement_type NOT IN ('opening', 'purchase', 'purchase_return', 'sale')
                    AND total_cost_paisa IS NULL AND unit_cost_paisa IS NULL)
                """);

            t.HasCheckConstraint("ck_movement_cost_non_negative", """
                (total_cost_paisa IS NULL OR total_cost_paisa >= 0)
                AND (unit_cost_paisa IS NULL OR unit_cost_paisa >= 0)
                """);

            t.HasCheckConstraint("ck_movement_transfer_link", """
                (movement_type IN ('transfer_in', 'transfer_out') AND stock_transfer_id IS NOT NULL)
                OR (movement_type NOT IN ('transfer_in', 'transfer_out') AND stock_transfer_id IS NULL)
                """);

            // The "and location = kitchen" half of this rule is gone: with dynamic locations
            // the database can no longer name the sales point in SQL. "Sales deduct only from
            // the sales point" is service-layer rule 23.
            t.HasCheckConstraint("ck_movement_sale_link", """
                (movement_type = 'sale' AND order_item_id IS NOT NULL)
                OR (movement_type <> 'sale' AND order_item_id IS NULL)
                """);

            t.HasCheckConstraint("ck_movement_purchase_link", """
                (movement_type = 'purchase' AND purchase_line_id IS NOT NULL)
                OR (movement_type <> 'purchase' AND purchase_line_id IS NULL)
                """);

            t.HasCheckConstraint("ck_movement_return_link", """
                (movement_type = 'purchase_return' AND purchase_return_line_id IS NOT NULL)
                OR (movement_type <> 'purchase_return' AND purchase_return_line_id IS NULL)
                """);

            // Wastage always says why. Adjustment may. Nothing else carries a reason.
            t.HasCheckConstraint("ck_movement_reason_shape", """
                (movement_type = 'wastage' AND reason IS NOT NULL)
                OR movement_type = 'adjustment'
                OR (movement_type NOT IN ('wastage', 'adjustment') AND reason IS NULL)
                """);
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.MovementType)
            .HasConversion(new SnakeCaseEnumConverter<MovementType>())
            .IsRequired().HasMaxLength(20);

        b.Property(x => x.Reason)
            .HasConversion(new SnakeCaseEnumConverter<StockReason>())
            .HasMaxLength(20);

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

        b.HasIndex(x => new { x.StorageLocationId, x.CreatedAtUtc })
            .IsDescending(false, true)
            .HasDatabaseName("ix_movement_location_time");

        b.HasIndex(x => x.OrderItemId).HasDatabaseName("ix_movement_order_item");
        b.HasIndex(x => x.PurchaseLineId).HasDatabaseName("ix_movement_purchase_line");

        // FEFO balance lookup: what is left of this batch, in this room.
        b.HasIndex(x => new { x.StockBatchId, x.StorageLocationId })
            .HasDatabaseName("ix_movement_batch_location");

        // A movement can be reversed once.
        b.HasIndex(x => x.ReversesMovementId)
            .IsUnique()
            .HasDatabaseName("ux_movement_reverses");

        b.HasOne(x => x.InventoryItem)
            .WithMany()
            .HasForeignKey(x => x.InventoryItemId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.StorageLocation)
            .WithMany()
            .HasForeignKey(x => x.StorageLocationId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.StockBatch)
            .WithMany()
            .HasForeignKey(x => x.StockBatchId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.StockTransfer)
            .WithMany(t => t.Movements)
            .HasForeignKey(x => x.StockTransferId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.OrderItem)
            .WithMany()
            .HasForeignKey(x => x.OrderItemId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.PurchaseLine)
            .WithMany()
            .HasForeignKey(x => x.PurchaseLineId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.PurchaseReturnLine)
            .WithMany()
            .HasForeignKey(x => x.PurchaseReturnLineId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.ReversesMovement)
            .WithMany()
            .HasForeignKey(x => x.ReversesMovementId)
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
            t.HasCheckConstraint("ck_transfer_distinct_locations",
                "from_storage_location_id <> to_storage_location_id");

            t.HasCheckConstraint("ck_transfer_quantity_positive", "quantity_base > 0");
        });

        b.HasKey(x => x.Id);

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

        b.HasOne(x => x.FromStorageLocation)
            .WithMany()
            .HasForeignKey(x => x.FromStorageLocationId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.ToStorageLocation)
            .WithMany()
            .HasForeignKey(x => x.ToStorageLocationId)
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