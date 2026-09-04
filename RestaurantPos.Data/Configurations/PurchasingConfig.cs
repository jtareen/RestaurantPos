using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Conversions;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Data.Configurations;

public class SupplierConfig : IEntityTypeConfiguration<Supplier>
{
    public void Configure(EntityTypeBuilder<Supplier> b)
    {
        b.ToTable("supplier", t =>
        {
            t.HasCheckConstraint("ck_supplier_credit_days",
                "credit_days IS NULL OR credit_days >= 0");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.Name).IsRequired().HasMaxLength(120);
        b.Property(x => x.ContactPerson).HasMaxLength(80);
        b.Property(x => x.Phone).HasMaxLength(30);
        b.Property(x => x.Address).HasMaxLength(300);
        b.Property(x => x.Notes).HasMaxLength(500);
        b.Property(x => x.IsActive).IsRequired();
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => x.Name).IsUnique().HasDatabaseName("ux_supplier_name");
    }
}

public class PurchaseConfig : IEntityTypeConfiguration<Purchase>
{
    public void Configure(EntityTypeBuilder<Purchase> b)
    {
        b.ToTable("purchase", t =>
        {
            t.HasCheckConstraint("ck_purchase_tax_type", EnumSql.In<ChargeType>("tax_type"));

            t.HasCheckConstraint("ck_purchase_tax_mode",
                "tax_mode IS NULL OR " + EnumSql.In<TaxMode>("tax_mode"));

            t.HasCheckConstraint("ck_purchase_amounts_non_negative", """
                subtotal_paisa >= 0 AND discount_paisa >= 0 AND tax_paisa >= 0
                AND other_charges_paisa >= 0 AND total_paisa >= 0
                """);

            t.HasCheckConstraint("ck_purchase_discount_cap", "discount_paisa <= subtotal_paisa");

            // No tax has exactly one representation: type none, no rate, no mode, zero amount.
            // Rate is set only for percent, exactly as the order and settings tables do it.
            t.HasCheckConstraint("ck_purchase_tax_shape", """
                (tax_type = 'none' AND tax_mode IS NULL AND tax_rate IS NULL AND tax_paisa = 0)
                OR (tax_type = 'percent' AND tax_mode IS NOT NULL AND tax_rate IS NOT NULL)
                OR (tax_type = 'amount' AND tax_mode IS NOT NULL AND tax_rate IS NULL)
                """);

            t.HasCheckConstraint("ck_purchase_tax_rate_range",
                "tax_rate IS NULL OR (tax_rate >= 0 AND tax_rate <= 100)");

            // Exclusive tax sits on top of the bill; inclusive tax is already inside the line
            // totals, so the bill does not grow by it. IS DISTINCT FROM covers the null mode
            // that "no tax" carries, where tax_paisa is 0 and the two branches agree anyway.
            t.HasCheckConstraint("ck_purchase_total", """
                (tax_mode = 'inclusive'
                    AND total_paisa = subtotal_paisa - discount_paisa + other_charges_paisa)
                OR (tax_mode IS DISTINCT FROM 'inclusive'
                    AND total_paisa = subtotal_paisa - discount_paisa + tax_paisa + other_charges_paisa)
                """);

            t.HasCheckConstraint("ck_purchase_due_date",
                "due_date IS NULL OR due_date >= purchase_date");

            t.HasCheckConstraint("ck_purchase_voided_shape", """
                (is_voided AND voided_at_utc IS NOT NULL AND voided_by_user_id IS NOT NULL)
                OR (NOT is_voided AND voided_at_utc IS NULL AND voided_by_user_id IS NULL)
                """);
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.PurchaseNo).IsRequired().HasMaxLength(20);
        b.Property(x => x.PurchaseDate).IsRequired();
        b.Property(x => x.SupplierInvoiceNo).HasMaxLength(50);

        b.Property(x => x.SubtotalPaisa).IsRequired();
        b.Property(x => x.DiscountPaisa).IsRequired().HasDefaultValue(0);
        b.Property(x => x.OtherChargesPaisa).IsRequired().HasDefaultValue(0);
        b.Property(x => x.TotalPaisa).IsRequired();

        b.Property(x => x.TaxType)
            .HasConversion(new SnakeCaseEnumConverter<ChargeType>())
            .IsRequired().HasMaxLength(10)
            .HasDefaultValue(ChargeType.None);

        b.Property(x => x.TaxMode)
            .HasConversion(new SnakeCaseEnumConverter<TaxMode>())
            .HasMaxLength(10);

        b.Property(x => x.TaxRate).HasPrecision(5, 2);
        b.Property(x => x.TaxPaisa).IsRequired().HasDefaultValue(0);

        b.Property(x => x.Notes).HasMaxLength(500);
        b.Property(x => x.CreatedByUserId).IsRequired().HasMaxLength(450);
        b.Property(x => x.CreatedAtUtc).IsRequired();
        b.Property(x => x.IsVoided).IsRequired().HasDefaultValue(false);
        b.Property(x => x.VoidedByUserId).HasMaxLength(450);
        b.Property(x => x.VoidReason).HasMaxLength(200);

        b.HasIndex(x => x.PurchaseNo).IsUnique().HasDatabaseName("ux_purchase_no");

        // Named overloads are required: three indexes share date-ish property sets.
        b.HasIndex(x => x.PurchaseDate, "ix_purchase_date").IsDescending(true);

        b.HasIndex(x => new { x.SupplierId, x.PurchaseDate })
            .IsDescending(false, true)
            .HasDatabaseName("ix_purchase_supplier_date");

        // The overdue list. Voided bills owe nothing, so they stay out of the index entirely.
        b.HasIndex(x => x.DueDate, "ix_purchase_due_date").HasFilter("NOT is_voided");

        b.HasOne(x => x.Supplier)
            .WithMany(s => s.Purchases)
            .HasForeignKey(x => x.SupplierId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.StorageLocation)
            .WithMany()
            .HasForeignKey(x => x.StorageLocationId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.VoidedByUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class PurchaseLineConfig : IEntityTypeConfiguration<PurchaseLine>
{
    public void Configure(EntityTypeBuilder<PurchaseLine> b)
    {
        b.ToTable("purchase_line", t =>
        {
            t.HasCheckConstraint("ck_purchase_line_quantity_positive", "quantity_base > 0");
            t.HasCheckConstraint("ck_purchase_line_total_non_negative", "line_total_paisa >= 0");
            t.HasCheckConstraint("ck_purchase_line_unit_cost_non_negative",
                "unit_cost_per_base_paisa >= 0");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.LineNo).IsRequired();
        b.Property(x => x.ItemNameSnapshot).IsRequired().HasMaxLength(120);
        b.Property(x => x.QuantityBase).IsRequired().HasPrecision(14, 3);
        b.Property(x => x.QuantityEntered).HasPrecision(14, 3);
        b.Property(x => x.EnteredUnitSnapshot).HasMaxLength(20);
        b.Property(x => x.UnitsPerPurchaseSnapshot).HasPrecision(14, 3);
        b.Property(x => x.LineTotalPaisa).IsRequired();
        b.Property(x => x.UnitCostPerBasePaisa).IsRequired().HasPrecision(14, 4);
        b.Property(x => x.BatchCode).HasMaxLength(40);
        b.Property(x => x.Notes).HasMaxLength(200);

        b.HasIndex(x => new { x.PurchaseId, x.LineNo })
            .IsUnique()
            .HasDatabaseName("ux_purchase_line_no");

        // "What did I pay for flour last time" and the item's purchase history.
        b.HasIndex(x => x.InventoryItemId).HasDatabaseName("ix_purchase_line_item");

        // Cascade matches order_item -> customer_order. Purchases are never deleted, so it
        // never fires; it is here so the relationship reads the same way as the order side.
        b.HasOne(x => x.Purchase)
            .WithMany(p => p.Lines)
            .HasForeignKey(x => x.PurchaseId)
            .OnDelete(DeleteBehavior.Cascade);

        // Reporting spine. Items only ever soft-delete, so this stays valid forever.
        b.HasOne(x => x.InventoryItem)
            .WithMany()
            .HasForeignKey(x => x.InventoryItemId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class PurchaseReturnConfig : IEntityTypeConfiguration<PurchaseReturn>
{
    public void Configure(EntityTypeBuilder<PurchaseReturn> b)
    {
        b.ToTable("purchase_return", t =>
        {
            t.HasCheckConstraint("ck_return_total_non_negative", "total_paisa >= 0");

            t.HasCheckConstraint("ck_return_voided_shape", """
                (is_voided AND voided_at_utc IS NOT NULL AND voided_by_user_id IS NOT NULL)
                OR (NOT is_voided AND voided_at_utc IS NULL AND voided_by_user_id IS NULL)
                """);
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.ReturnNo).IsRequired().HasMaxLength(20);
        b.Property(x => x.ReturnDate).IsRequired();
        b.Property(x => x.TotalPaisa).IsRequired();
        b.Property(x => x.Reason).HasMaxLength(200);
        b.Property(x => x.Notes).HasMaxLength(500);
        b.Property(x => x.CreatedByUserId).IsRequired().HasMaxLength(450);
        b.Property(x => x.CreatedAtUtc).IsRequired();
        b.Property(x => x.IsVoided).IsRequired().HasDefaultValue(false);
        b.Property(x => x.VoidedByUserId).HasMaxLength(450);
        b.Property(x => x.VoidReason).HasMaxLength(200);

        b.HasIndex(x => x.ReturnNo).IsUnique().HasDatabaseName("ux_purchase_return_no");
        b.HasIndex(x => x.PurchaseId).HasDatabaseName("ix_purchase_return_purchase");
        b.HasIndex(x => x.ReturnDate, "ix_purchase_return_date").IsDescending(true);

        // Restrict, not Cascade: a purchase is never deleted, and a return is a document in
        // its own right with its own number.
        b.HasOne(x => x.Purchase)
            .WithMany(p => p.Returns)
            .HasForeignKey(x => x.PurchaseId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.VoidedByUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class PurchaseReturnLineConfig : IEntityTypeConfiguration<PurchaseReturnLine>
{
    public void Configure(EntityTypeBuilder<PurchaseReturnLine> b)
    {
        b.ToTable("purchase_return_line", t =>
        {
            t.HasCheckConstraint("ck_return_line_quantity_positive", "quantity_base > 0");
            t.HasCheckConstraint("ck_return_line_total_non_negative", "line_total_paisa >= 0");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.QuantityBase).IsRequired().HasPrecision(14, 3);
        b.Property(x => x.LineTotalPaisa).IsRequired();

        // One row per original line per return; two goes at the same line are two returns.
        b.HasIndex(x => new { x.PurchaseReturnId, x.PurchaseLineId })
            .IsUnique()
            .HasDatabaseName("ux_return_line_purchase_line");

        // The returned-so-far cap is a SUM over this index.
        b.HasIndex(x => x.PurchaseLineId).HasDatabaseName("ix_return_line_purchase_line");

        b.HasOne(x => x.PurchaseReturn)
            .WithMany(r => r.Lines)
            .HasForeignKey(x => x.PurchaseReturnId)
            .OnDelete(DeleteBehavior.Cascade);

        b.HasOne(x => x.PurchaseLine)
            .WithMany(l => l.ReturnLines)
            .HasForeignKey(x => x.PurchaseLineId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class SupplierPaymentConfig : IEntityTypeConfiguration<SupplierPayment>
{
    public void Configure(EntityTypeBuilder<SupplierPayment> b)
    {
        b.ToTable("supplier_payment", t =>
        {
            t.HasCheckConstraint("ck_payment_direction", EnumSql.In<PaymentDirection>("direction"));
            t.HasCheckConstraint("ck_payment_method", EnumSql.In<PaymentMethod>("method"));

            // Direction carries the sign, so the amount never needs to.
            t.HasCheckConstraint("ck_payment_amount_positive", "amount_paisa > 0");

            t.HasCheckConstraint("ck_payment_voided_shape", """
                (is_voided AND voided_at_utc IS NOT NULL AND voided_by_user_id IS NOT NULL)
                OR (NOT is_voided AND voided_at_utc IS NULL AND voided_by_user_id IS NULL)
                """);
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.PaymentNo).IsRequired().HasMaxLength(20);
        b.Property(x => x.PaymentDate).IsRequired();
        b.Property(x => x.AmountPaisa).IsRequired();

        b.Property(x => x.Direction)
            .HasConversion(new SnakeCaseEnumConverter<PaymentDirection>())
            .IsRequired().HasMaxLength(10);

        b.Property(x => x.Method)
            .HasConversion(new SnakeCaseEnumConverter<PaymentMethod>())
            .IsRequired().HasMaxLength(20);

        b.Property(x => x.Reference).HasMaxLength(60);
        b.Property(x => x.Notes).HasMaxLength(500);
        b.Property(x => x.CreatedByUserId).IsRequired().HasMaxLength(450);
        b.Property(x => x.CreatedAtUtc).IsRequired();
        b.Property(x => x.IsVoided).IsRequired().HasDefaultValue(false);
        b.Property(x => x.VoidedByUserId).HasMaxLength(450);
        b.Property(x => x.VoidReason).HasMaxLength(200);

        b.HasIndex(x => x.PaymentNo).IsUnique().HasDatabaseName("ux_payment_no");
        b.HasIndex(x => x.PaymentDate, "ix_payment_date").IsDescending(true);

        b.HasIndex(x => new { x.SupplierId, x.PaymentDate })
            .IsDescending(false, true)
            .HasDatabaseName("ix_payment_supplier_date");

        b.HasOne(x => x.Supplier)
            .WithMany(s => s.Payments)
            .HasForeignKey(x => x.SupplierId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.VoidedByUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class PaymentAllocationConfig : IEntityTypeConfiguration<PaymentAllocation>
{
    public void Configure(EntityTypeBuilder<PaymentAllocation> b)
    {
        b.ToTable("payment_allocation", t =>
        {
            t.HasCheckConstraint("ck_allocation_amount_positive", "amount_paisa > 0");
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.AmountPaisa).IsRequired();

        b.HasIndex(x => new { x.SupplierPaymentId, x.PurchaseId })
            .IsUnique()
            .HasDatabaseName("ux_allocation_payment_purchase");

        // "Is this bill paid?" is a SUM over this index.
        b.HasIndex(x => x.PurchaseId).HasDatabaseName("ix_allocation_purchase");

        // Cascade is correct here and nowhere else in this module: allocations are linkage,
        // not money, and voiding a payment deletes them so every per-bill figure recomputes
        // with no filter. The money itself stays, twice over, in the ledger.
        b.HasOne(x => x.SupplierPayment)
            .WithMany(p => p.Allocations)
            .HasForeignKey(x => x.SupplierPaymentId)
            .OnDelete(DeleteBehavior.Cascade);

        b.HasOne(x => x.Purchase)
            .WithMany(p => p.Allocations)
            .HasForeignKey(x => x.PurchaseId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class SupplierLedgerEntryConfig : IEntityTypeConfiguration<SupplierLedgerEntry>
{
    public void Configure(EntityTypeBuilder<SupplierLedgerEntry> b)
    {
        b.ToTable("supplier_ledger_entry", t =>
        {
            t.HasCheckConstraint("ck_ledger_type",
                EnumSql.In<SupplierLedgerEntryType>("entry_type"));

            t.HasCheckConstraint("ck_ledger_amount_nonzero", "amount_paisa <> 0");

            // Each type points at exactly the document it came from, and nothing else.
            t.HasCheckConstraint("ck_ledger_document_shape", """
                (entry_type = 'purchase' AND purchase_id IS NOT NULL
                    AND purchase_return_id IS NULL AND supplier_payment_id IS NULL)
                OR (entry_type = 'purchase_return' AND purchase_return_id IS NOT NULL
                    AND purchase_id IS NULL AND supplier_payment_id IS NULL)
                OR (entry_type = 'payment' AND supplier_payment_id IS NOT NULL
                    AND purchase_id IS NULL AND purchase_return_id IS NULL)
                OR (entry_type IN ('opening', 'adjustment') AND purchase_id IS NULL
                    AND purchase_return_id IS NULL AND supplier_payment_id IS NULL)
                """);

            // Positive means we owe more. A purchase always increases the debt and a return
            // always reduces it; payment, opening and adjustment can go either way, so they
            // carry no sign rule. A reversal waives the rule entirely.
            t.HasCheckConstraint("ck_ledger_sign", """
                reverses_entry_id IS NOT NULL
                OR (entry_type = 'purchase' AND amount_paisa > 0)
                OR (entry_type = 'purchase_return' AND amount_paisa < 0)
                OR entry_type IN ('opening', 'payment', 'adjustment')
                """);
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.EntryDate).IsRequired();

        b.Property(x => x.EntryType)
            .HasConversion(new SnakeCaseEnumConverter<SupplierLedgerEntryType>())
            .IsRequired().HasMaxLength(20);

        b.Property(x => x.AmountPaisa).IsRequired();
        b.Property(x => x.Notes).HasMaxLength(300);
        b.Property(x => x.CreatedByUserId).IsRequired().HasMaxLength(450);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        // The statement view. Ordered by (entry_date, id) so a backdated document lands in
        // the right place and the running balance in the query stays monotonic.
        b.HasIndex(x => new { x.SupplierId, x.EntryDate, x.Id })
            .HasDatabaseName("ix_ledger_supplier_date");

        // One opening balance per supplier, ever.
        b.HasIndex(x => x.SupplierId, "ux_ledger_opening_per_supplier")
            .IsUnique()
            .HasFilter("entry_type = 'opening'");

        // An entry can be reversed once.
        b.HasIndex(x => x.ReversesEntryId)
            .IsUnique()
            .HasDatabaseName("ux_ledger_reverses");

        b.HasOne(x => x.Supplier)
            .WithMany(s => s.LedgerEntries)
            .HasForeignKey(x => x.SupplierId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.Purchase)
            .WithMany()
            .HasForeignKey(x => x.PurchaseId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.PurchaseReturn)
            .WithMany()
            .HasForeignKey(x => x.PurchaseReturnId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.SupplierPayment)
            .WithMany()
            .HasForeignKey(x => x.SupplierPaymentId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne(x => x.ReversesEntry)
            .WithMany()
            .HasForeignKey(x => x.ReversesEntryId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class DocumentCounterConfig : IEntityTypeConfiguration<DocumentCounter>
{
    public void Configure(EntityTypeBuilder<DocumentCounter> b)
    {
        b.ToTable("document_counter", t =>
        {
            t.HasCheckConstraint("ck_document_counter_positive", "next_number >= 1");
        });

        b.HasKey(x => x.Key);

        b.Property(x => x.Key).HasMaxLength(30);
        b.Property(x => x.NextNumber).IsRequired().HasDefaultValue(1);
    }
}