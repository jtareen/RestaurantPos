using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Data;

public class AppDbContext : IdentityDbContext<ApplicationUser>
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    // your frozen Phase 1 DbSets go here

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);   // required — configures Identity tables

        b.Entity<ApplicationUser>(e =>
        {
            e.Property(x => x.DisplayName).HasMaxLength(100);
            e.Property(x => x.WaiterCode).HasMaxLength(20);
            e.HasIndex(x => x.WaiterCode).IsUnique();
        });

        // Order → user FK with no navigation property
        // b.Entity<Order>()
        //     .HasOne<ApplicationUser>()
        //     .WithMany()
        //     .HasForeignKey(o => o.WaiterId)
        //     .OnDelete(DeleteBehavior.Restrict);
    }
}