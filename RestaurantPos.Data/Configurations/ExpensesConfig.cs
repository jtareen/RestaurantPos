using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Conversions;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Data.Configurations;

public class ExpenseCategoryConfig : IEntityTypeConfiguration<ExpenseCategory>
{
    public void Configure(EntityTypeBuilder<ExpenseCategory> b)
    {
        b.ToTable("expense_category");

        b.HasKey(x => x.Id);

        b.Property(x => x.Name).IsRequired().HasMaxLength(80);
        b.Property(x => x.IsActive).IsRequired();
        b.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        b.HasIndex(x => x.Name).IsUnique().HasDatabaseName("ux_expense_category_name");
    }
}

public class ExpenseConfig : IEntityTypeConfiguration<Expense>
{
    public void Configure(EntityTypeBuilder<Expense> b)
    {
        b.ToTable("expense", t =>
        {
            t.HasCheckConstraint("ck_expense_payment_status",
                EnumSql.In<ExpensePaymentStatus>("payment_status"));

            t.HasCheckConstraint("ck_expense_amount_positive", "amount_paisa > 0");

            t.HasCheckConstraint("ck_expense_paid_shape", """
                (payment_status = 'paid' AND paid_at_utc IS NOT NULL)
                OR (payment_status = 'unpaid' AND paid_at_utc IS NULL)
                """);
        });

        b.HasKey(x => x.Id);

        b.Property(x => x.ExpenseDate).IsRequired();
        b.Property(x => x.AmountPaisa).IsRequired();

        b.Property(x => x.PaymentStatus)
            .HasConversion(new SnakeCaseEnumConverter<ExpensePaymentStatus>())
            .IsRequired().HasMaxLength(10);

        b.Property(x => x.VendorName).HasMaxLength(120);
        b.Property(x => x.Notes).HasMaxLength(500);
        b.Property(x => x.CreatedByUserId).IsRequired().HasMaxLength(450);
        b.Property(x => x.CreatedAtUtc).IsRequired();

        // Named overloads are required: two indexes share the expense_date property set.
        b.HasIndex(x => x.ExpenseDate, "ix_expense_date");
        b.HasIndex(x => x.ExpenseCategoryId).HasDatabaseName("ix_expense_category");

        b.HasIndex(x => x.ExpenseDate, "ix_expense_unpaid")
            .HasFilter("payment_status = 'unpaid'");

        // Restrict: a category with any expense cannot be deleted, only deactivated.
        b.HasOne(x => x.ExpenseCategory)
            .WithMany(c => c.Expenses)
            .HasForeignKey(x => x.ExpenseCategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}