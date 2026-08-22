using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RestaurantPos.Data.Conversions;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Data.Configurations;

public class UserPreferenceConfig : IEntityTypeConfiguration<UserPreference>
{
    public void Configure(EntityTypeBuilder<UserPreference> b)
    {
        b.ToTable("user_preference", t =>
            t.HasCheckConstraint("ck_user_preference_menu_language",
                EnumSql.In<DisplayLanguage>("menu_language")));

        // The user id is the key. A surrogate would allow two preference rows for one person,
        // which has no meaning.
        b.HasKey(x => x.UserId);
        b.Property(x => x.UserId).HasMaxLength(450);

        b.Property(x => x.MenuLanguage)
            .HasConversion(new SnakeCaseEnumConverter<DisplayLanguage>())
            .IsRequired().HasMaxLength(10)
            .HasDefaultValue(DisplayLanguage.English);

        // Cascade, unlike every financially significant FK in this schema. A screen preference
        // has no reason to outlive the person who set it, and nothing reports on one.
        b.HasOne<ApplicationUser>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}