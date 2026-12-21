using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Conversions;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Data.Configurations;

public class RestaurantSettingsConfig : IEntityTypeConfiguration<RestaurantSettings>
{
    public void Configure(EntityTypeBuilder<RestaurantSettings> b)
    {
        b.ToTable("restaurant_settings", t =>
        {
            t.HasCheckConstraint("ck_settings_singleton", "id = 1");

            t.HasCheckConstraint("ck_settings_charge_types",
                $"{EnumSql.In<ChargeType>("service_charge_type")} AND {EnumSql.In<ChargeType>("tax_type")}");

            t.HasCheckConstraint("ck_service_charge_shape", """
                (service_charge_type = 'percent' AND service_charge_rate IS NOT NULL AND service_charge_amount_paisa IS NULL)
                OR (service_charge_type = 'amount' AND service_charge_amount_paisa IS NOT NULL AND service_charge_rate IS NULL)
                OR (service_charge_type = 'none' AND service_charge_rate IS NULL AND service_charge_amount_paisa IS NULL)
                """);

            t.HasCheckConstraint("ck_tax_shape", """
                (tax_type = 'percent' AND tax_rate IS NOT NULL AND tax_amount_paisa IS NULL)
                OR (tax_type = 'amount' AND tax_amount_paisa IS NOT NULL AND tax_rate IS NULL)
                OR (tax_type = 'none' AND tax_rate IS NULL AND tax_amount_paisa IS NULL)
                """);

            t.HasCheckConstraint("ck_rates_range", """
                (service_charge_rate IS NULL OR (service_charge_rate >= 0 AND service_charge_rate <= 100))
                AND (tax_rate IS NULL OR (tax_rate >= 0 AND tax_rate <= 100))
                """);

            t.HasCheckConstraint("ck_settings_amounts_non_negative", """
                (service_charge_amount_paisa IS NULL OR service_charge_amount_paisa >= 0)
                AND (tax_amount_paisa IS NULL OR tax_amount_paisa >= 0)
                """);

            // --- Purchase tax: what the restaurant pays its suppliers, not what it charges
            //     its customers. Off by default. ---

            t.HasCheckConstraint("ck_settings_purchase_tax_mode",
                "purchase_tax_mode IS NULL OR " + EnumSql.In<TaxMode>("purchase_tax_mode"));

            // Enabled means both defaults are set; disabled means neither is. One state,
            // one representation, same as every other shape check in this schema.
            t.HasCheckConstraint("ck_settings_purchase_tax_shape", """
                (purchase_tax_enabled AND purchase_tax_rate IS NOT NULL AND purchase_tax_mode IS NOT NULL)
                OR (NOT purchase_tax_enabled AND purchase_tax_rate IS NULL AND purchase_tax_mode IS NULL)
                """);

            t.HasCheckConstraint("ck_settings_purchase_tax_rate_range",
                "purchase_tax_rate IS NULL OR (purchase_tax_rate >= 0 AND purchase_tax_rate <= 100)");

            t.HasCheckConstraint("ck_settings_receipt_print_mode",
                EnumSql.In<ReceiptPrintMode>("receipt_print_mode"));

            t.HasCheckConstraint("ck_settings_service_mode",
                EnumSql.In<ServiceMode>("service_mode"));
        });

        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();

        b.Property(x => x.RestaurantName).IsRequired().HasMaxLength(120);
        b.Property(x => x.Address).HasMaxLength(300);
        b.Property(x => x.Phone).HasMaxLength(30);
        b.Property(x => x.LogoPath).HasMaxLength(255);

        b.Property(x => x.ServiceChargeType)
            .HasConversion(new SnakeCaseEnumConverter<ChargeType>())
            .IsRequired().HasMaxLength(10);
        b.Property(x => x.ServiceChargeRate).HasPrecision(5, 2);

        b.Property(x => x.TaxType)
            .HasConversion(new SnakeCaseEnumConverter<ChargeType>())
            .IsRequired().HasMaxLength(10);
        b.Property(x => x.TaxRate).HasPrecision(5, 2);

        b.Property(x => x.PurchaseTaxEnabled).IsRequired().HasDefaultValue(false);
        b.Property(x => x.PurchaseTaxRate).HasPrecision(5, 2);
        b.Property(x => x.PurchaseTaxMode)
            .HasConversion(new SnakeCaseEnumConverter<TaxMode>())
            .HasMaxLength(10);

        // Default true for existing rows. The sentinel matches the CLR default, so EF still sends
        // an explicit false on insert instead of leaving it to the column default.
        b.Property(x => x.WaitersCanSignIn).IsRequired().HasDefaultValue(true).HasSentinel(true);

        // Default false for existing rows: today's behaviour, no waiter picker.
        b.Property(x => x.AssignWaiterToOrders).IsRequired().HasDefaultValue(false);

        // Default false for existing rows: today's behaviour, the picker lists every waiter.
        b.Property(x => x.ShowOnlyTableWaiters).IsRequired().HasDefaultValue(false);

        // Default 'always' for existing rows: today's behaviour. Always is also the CLR default
        // and the sentinel, so a new row left at Always takes the column default — the same value.
        b.Property(x => x.ReceiptPrintMode)
            .HasConversion(new SnakeCaseEnumConverter<ReceiptPrintMode>())
            .IsRequired().HasMaxLength(10)
            .HasDefaultValue(ReceiptPrintMode.Always).HasSentinel(ReceiptPrintMode.Always);

        // Default 'tables' for existing rows: today's till. Same default-and-sentinel pairing as
        // the receipt print mode above.
        b.Property(x => x.ServiceMode)
            .HasConversion(new SnakeCaseEnumConverter<ServiceMode>())
            .IsRequired().HasMaxLength(10)
            .HasDefaultValue(ServiceMode.Tables).HasSentinel(ServiceMode.Tables);
    }
}

public class BusinessDayConfig : IEntityTypeConfiguration<BusinessDay>
{
    public void Configure(EntityTypeBuilder<BusinessDay> b)
    {
        b.ToTable("business_day", t =>
        {
            t.HasCheckConstraint("ck_business_day_status",
                EnumSql.In<BusinessDayStatus>("status"));

            t.HasCheckConstraint("ck_business_day_closure", """
                (status = 'open' AND closed_at_utc IS NULL AND closed_by_user_id IS NULL)
                OR (status = 'closed' AND closed_at_utc IS NOT NULL AND closed_at_utc > opened_at_utc)
                """);

            t.HasCheckConstraint("ck_next_order_num_positive", "next_order_num >= 1");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.BusinessDate).IsRequired();
        b.Property(x => x.OpenedAtUtc).IsRequired();

        b.Property(x => x.Status)
            .HasConversion(new SnakeCaseEnumConverter<BusinessDayStatus>())
            .IsRequired().HasMaxLength(10);

        b.Property(x => x.OpenedByUserId).IsRequired().HasMaxLength(450);
        b.Property(x => x.ClosedByUserId).HasMaxLength(450);
        b.Property(x => x.NextOrderNum).IsRequired().HasDefaultValue(1);

        // At most one open day at any moment.
        b.HasIndex(x => x.Status)
            .IsUnique()
            .HasFilter("status = 'open'")
            .HasDatabaseName("ux_one_open_day");

        // business_date is deliberately NOT unique - pressing the rollover button twice in
        // one calendar day produces two rows sharing a date. Group reports by id.
        b.HasIndex(x => x.BusinessDate).HasDatabaseName("ix_business_day_date");

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.OpenedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.ClosedByUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class CustomerOrderConfig : IEntityTypeConfiguration<CustomerOrder>
{
    public void Configure(EntityTypeBuilder<CustomerOrder> b)
    {
        b.ToTable("customer_order", t =>
        {
            t.HasCheckConstraint("ck_order_type", EnumSql.In<OrderType>("order_type"));
            t.HasCheckConstraint("ck_order_status", EnumSql.In<OrderStatus>("status"));

            t.HasCheckConstraint("ck_order_charge_types",
                $"{EnumSql.In<ChargeType>("discount_type")} " +
                $"AND {EnumSql.In<ChargeType>("service_charge_type")} " +
                $"AND {EnumSql.In<ChargeType>("tax_type")}");

            // Postgres composite FKs default to MATCH SIMPLE, which skips enforcement
            // entirely when any column is NULL. Without this, a take-away order could
            // carry a stray dining_table_id and the FK would not object.
            //
            // No placement at all is valid for either type: that is a counter-mode order, eaten
            // in or taken away. A table still never comes without its area, and take-away still
            // never has either.
            t.HasCheckConstraint("ck_order_area_by_type", """
                (order_type = 'dine_in' AND area_id IS NOT NULL)
                OR (area_id IS NULL AND dining_table_id IS NULL)
                """);

            t.HasCheckConstraint("ck_order_cancelled_shape", """
                (status = 'cancelled' AND cancelled_at_utc IS NOT NULL AND cancelled_by_user_id IS NOT NULL)
                OR (status <> 'cancelled' AND cancelled_at_utc IS NULL AND cancelled_by_user_id IS NULL)
                """);

            // A pending order is not in the workflow yet, so it has no stage. Everything past
            // confirmation does, including after payment — history has to be able to say which
            // column a bill was in when it was settled.
            t.HasCheckConstraint("ck_order_stage_shape", """
                (status = 'pending' AND order_stage_id IS NULL)
                OR (status = 'in_progress' AND order_stage_id IS NOT NULL
                    AND stage_entered_at_utc IS NOT NULL)
                OR status IN ('completed', 'cancelled')
                """);

            // Only completed orders can be voided.
            t.HasCheckConstraint("ck_order_voided_shape", """
                (is_voided AND status = 'completed' AND voided_at_utc IS NOT NULL
                    AND voided_by_user_id IS NOT NULL AND voided_business_day_id IS NOT NULL)
                OR (NOT is_voided AND voided_at_utc IS NULL AND voided_by_user_id IS NULL
                    AND voided_business_day_id IS NULL)
                """);

            t.HasCheckConstraint("ck_order_amounts_non_negative", """
                subtotal_paisa >= 0 AND discount_paisa >= 0 AND service_charge_paisa >= 0
                AND tax_paisa >= 0 AND total_paisa >= 0
                """);

            // Rounding is always up, never down, and never crosses a rupee.
            t.HasCheckConstraint("ck_order_rounding_range",
                "rounding_adjustment_paisa >= 0 AND rounding_adjustment_paisa <= 99");

            // Every bill total is a whole rupee.
            t.HasCheckConstraint("ck_order_total_whole_rupees", "total_paisa % 100 = 0");

            t.HasCheckConstraint("ck_order_discount_cap", "discount_paisa <= subtotal_paisa");

            t.HasCheckConstraint("ck_order_num_positive", "order_num >= 1");

            t.HasCheckConstraint("ck_order_discount_shape", """
                (discount_type = 'percent' AND discount_rate IS NOT NULL)
                OR (discount_type <> 'percent' AND discount_rate IS NULL)
                """);

            t.HasCheckConstraint("ck_order_service_charge_shape", """
                (service_charge_type = 'percent' AND service_charge_rate IS NOT NULL)
                OR (service_charge_type <> 'percent' AND service_charge_rate IS NULL)
                """);

            t.HasCheckConstraint("ck_order_tax_shape", """
                (tax_type = 'percent' AND tax_rate IS NOT NULL)
                OR (tax_type <> 'percent' AND tax_rate IS NULL)
                """);
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.OrderType)
            .HasConversion(new SnakeCaseEnumConverter<OrderType>())
            .IsRequired().HasMaxLength(10);

        // 20 rather than 10: 'in_progress' is eleven characters. Every other enum column here
        // stays at 10, which their values still fit inside — this is the only one that outgrew
        // it, and widening the rest would be churn for nothing.
        b.Property(x => x.Status)
            .HasConversion(new SnakeCaseEnumConverter<OrderStatus>())
            .IsRequired().HasMaxLength(20);

        b.Property(x => x.TakenByUserId).IsRequired().HasMaxLength(450);
        b.Property(x => x.AssignedWaiterUserId).HasMaxLength(450);
        b.Property(x => x.CancelledByUserId).HasMaxLength(450);
        b.Property(x => x.RestoredByUserId).HasMaxLength(450);
        b.Property(x => x.RestoredCancelledByUserId).HasMaxLength(450);
        b.Property(x => x.VoidedByUserId).HasMaxLength(450);

        b.Property(x => x.DiscountType)
            .HasConversion(new SnakeCaseEnumConverter<ChargeType>())
            .IsRequired().HasMaxLength(10);
        b.Property(x => x.DiscountRate).HasPrecision(5, 2);

        b.Property(x => x.ServiceChargeType)
            .HasConversion(new SnakeCaseEnumConverter<ChargeType>())
            .IsRequired().HasMaxLength(10);
        b.Property(x => x.ServiceChargeRate).HasPrecision(5, 2);

        b.Property(x => x.TaxType)
            .HasConversion(new SnakeCaseEnumConverter<ChargeType>())
            .IsRequired().HasMaxLength(10);
        b.Property(x => x.TaxRate).HasPrecision(5, 2);

        b.Property(x => x.Notes).HasMaxLength(500);
        b.Property(x => x.CancelReason).HasMaxLength(200);
        b.Property(x => x.RestoredCancelReason).HasMaxLength(200);
        b.Property(x => x.VoidReason).HasMaxLength(200);
        b.Property(x => x.IsVoided).IsRequired().HasDefaultValue(false);

        b.Property(x => x.CreatedAtUtc).IsRequired();

        // --- Indexes ---

        b.HasIndex(x => new { x.BusinessDayId, x.OrderNum })
            .IsUnique()
            .HasDatabaseName("ux_order_day_num");

        // One live order per table. Area-only and take-away rows have a null table,
        // so an area holds unlimited concurrent orders.
        b.HasIndex(x => x.DiningTableId)
            .IsUnique()
            .HasFilter("dining_table_id IS NOT NULL AND status NOT IN ('completed', 'cancelled')")
            .HasDatabaseName("ux_open_order_per_table");

        b.HasIndex(x => x.BusinessDayId).HasDatabaseName("ix_order_business_day");

        // The live-orders board: the hottest query in the app.
        b.HasIndex(x => x.Status)
            .HasFilter("status NOT IN ('completed', 'cancelled')")
            .HasDatabaseName("ix_order_status");

        b.HasIndex(x => x.TakenByUserId).HasDatabaseName("ix_order_taken_by");

        // Per-waiter settlement and the history filter look orders up by their waiter.
        b.HasIndex(x => x.AssignedWaiterUserId).HasDatabaseName("ix_order_assigned_waiter");

        // The board groups live orders by stage, so this is the second half of the same query
        // ix_order_status serves.
        b.HasIndex(x => x.OrderStageId)
            .HasFilter("status = 'in_progress'")
            .HasDatabaseName("ix_order_stage");

        // --- Relationships ---

        b.HasOne(x => x.BusinessDay)
            .WithMany(d => d.Orders)
            .HasForeignKey(x => x.BusinessDayId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<BusinessDay>()
            .WithMany()
            .HasForeignKey(x => x.VoidedBusinessDayId)
            .OnDelete(DeleteBehavior.Restrict);

        // Restrict, like every other reporting FK here: a stage that has ever held an order is
        // retired rather than deleted, or a completed bill loses the name of its own column.
        b.HasOne(x => x.OrderStage)
            .WithMany()
            .HasForeignKey(x => x.OrderStageId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.Area)
            .WithMany()
            .HasForeignKey(x => x.AreaId)
            .OnDelete(DeleteBehavior.Restrict);

        // Composite FK: prevents an order claiming a table that lives in another area.
        // Targets the dining_table (id, area_id) alternate key.
        b.HasOne(x => x.DiningTable)
            .WithMany()
            .HasForeignKey(x => new { x.DiningTableId, x.AreaId })
            .HasPrincipalKey(t => new { t.Id, t.AreaId })
            .OnDelete(DeleteBehavior.Restrict)
            .HasConstraintName("fk_customer_order_dining_table_id_area_id");

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.TakenByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.AssignedWaiterUserId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.CancelledByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.VoidedByUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class OrderItemConfig : IEntityTypeConfiguration<OrderItem>
{
    public void Configure(EntityTypeBuilder<OrderItem> b)
    {
        b.ToTable("order_item", t =>
        {
            t.HasCheckConstraint("ck_order_item_line_type", EnumSql.In<LineType>("line_type"));

            t.HasCheckConstraint("ck_order_item_quantity_positive", "quantity > 0");

            t.HasCheckConstraint("ck_order_item_total",
                "total_price_paisa = unit_price_paisa * quantity");

            // Deal components carry the variant and the snapshots but never the money.
            t.HasCheckConstraint("ck_order_item_component_shape", """
                (line_type = 'deal_component' AND parent_order_item_id IS NOT NULL
                    AND unit_price_paisa = 0 AND total_price_paisa = 0
                    AND menu_item_id IS NOT NULL AND item_name_snapshot IS NOT NULL)
                OR (line_type <> 'deal_component' AND parent_order_item_id IS NULL)
                """);

            // The deal header carries the bundle price and no menu item.
            t.HasCheckConstraint("ck_order_item_deal_header_shape", """
                (line_type = 'deal_header' AND deal_id IS NOT NULL
                    AND deal_name_snapshot IS NOT NULL AND menu_item_id IS NULL)
                OR (line_type <> 'deal_header' AND deal_name_snapshot IS NULL
                    AND deal_name_ur_snapshot IS NULL)
                """);

            t.HasCheckConstraint("ck_order_item_plain_shape", """
                (line_type = 'item' AND menu_item_id IS NOT NULL AND item_name_snapshot IS NOT NULL)
                OR line_type <> 'item'
                """);

            // The stamps go with *any* cancellation, whole or partial — a partial one leaves
            // is_voided false, so keying the shape on that flag alone would forbid it.
            // void_reason stays deliberately optional.
            t.HasCheckConstraint("ck_order_item_voided_shape", """
                ((is_voided OR voided_quantity > 0)
                    AND voided_at_utc IS NOT NULL AND voided_by_user_id IS NOT NULL)
                OR (NOT is_voided AND voided_quantity = 0
                    AND voided_at_utc IS NULL AND voided_by_user_id IS NULL)
                """);

            // Strictly less than quantity. Cancelling every unit is is_voided, so the two can
            // never disagree about whether a line is dead.
            t.HasCheckConstraint("ck_order_item_voided_quantity", """
                voided_quantity >= 0 AND voided_quantity < quantity
                """);

            t.HasCheckConstraint("ck_order_item_kot_batch", """
                (kot_printed_at_utc IS NULL AND kot_batch_no IS NULL)
                OR (kot_printed_at_utc IS NOT NULL AND kot_batch_no IS NOT NULL AND kot_batch_no >= 1)
                """);

            // Stock only ever leaves the kitchen for lines the kitchen has actually seen.
            t.HasCheckConstraint("ck_order_item_deduction_after_kot", """
                stock_deducted_at_utc IS NULL OR kot_printed_at_utc IS NOT NULL
                """);
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.LineNo).IsRequired();

        b.Property(x => x.LineType)
            .HasConversion(new SnakeCaseEnumConverter<LineType>())
            .IsRequired().HasMaxLength(20);

        b.Property(x => x.ItemNameSnapshot).HasMaxLength(120);
        b.Property(x => x.ItemNameUrSnapshot).HasMaxLength(120);
        b.Property(x => x.VariantNameSnapshot).HasMaxLength(60);
        b.Property(x => x.VariantNameUrSnapshot).HasMaxLength(60);
        b.Property(x => x.DealNameSnapshot).HasMaxLength(120);
        b.Property(x => x.DealNameUrSnapshot).HasMaxLength(120);
        b.Property(x => x.Notes).HasMaxLength(200);
        b.Property(x => x.VoidReason).HasMaxLength(200);
        b.Property(x => x.VoidedByUserId).HasMaxLength(450);
        b.Property(x => x.IsVoided).IsRequired().HasDefaultValue(false);
        // True by default so the migration marks every existing line kitchen-bound, matching the
        // menu-side default. The safe direction in both places.
        b.Property(x => x.SendsToKitchen).IsRequired().HasDefaultValue(true);

        // Defaulted at the database too, so the migration fills existing rows without a script.
        b.Property(x => x.VoidedQuantity).IsRequired().HasDefaultValue(0);

        b.Property(x => x.CreatedAtUtc).IsRequired();

        // --- Indexes ---

        b.HasIndex(x => new { x.OrderId, x.LineNo }).HasDatabaseName("ix_order_item_order");

        // Named overload is required: two indexes share the order_id property set.
        b.HasIndex(x => x.OrderId, "ix_order_item_unprinted")
            .HasFilter("kot_printed_at_utc IS NULL");

        b.HasIndex(x => x.ParentOrderItemId).HasDatabaseName("ix_order_item_parent");

        b.HasIndex(x => x.MenuItemId).HasDatabaseName("ix_order_item_menu_item");

        b.HasIndex(x => x.OrderId, "ix_order_item_pending_deduction")
            .HasFilter("kot_printed_at_utc IS NOT NULL AND stock_deducted_at_utc IS NULL");

        // --- Relationships ---

        b.HasOne(x => x.Order)
            .WithMany(o => o.Items)
            .HasForeignKey(x => x.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        // Cascade, not Restrict: deleting an unprinted deal header must take its
        // components with it, and it keeps the order-level cascade viable.
        b.HasOne(x => x.Parent)
            .WithMany(x => x.Components)
            .HasForeignKey(x => x.ParentOrderItemId)
            .OnDelete(DeleteBehavior.Cascade);

        // Reporting spine. Menu items only ever soft-delete, so this stays valid forever.
        b.HasOne(x => x.MenuItem)
            .WithMany()
            .HasForeignKey(x => x.MenuItemId)
            .OnDelete(DeleteBehavior.Restrict);

        // Drill-down only - variants are hard-deletable and the snapshots carry the data.
        b.HasOne(x => x.MenuItemVariant)
            .WithMany()
            .HasForeignKey(x => x.MenuItemVariantId)
            .OnDelete(DeleteBehavior.SetNull);

        b.HasOne(x => x.Deal)
            .WithMany()
            .HasForeignKey(x => x.DealId)
            .OnDelete(DeleteBehavior.SetNull);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.VoidedByUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}