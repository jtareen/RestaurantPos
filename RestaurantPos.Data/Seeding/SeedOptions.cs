namespace RestaurantPos.Data.Seeding;

/// <summary>
/// Bound from the "Seed" configuration section. Only used on a fresh database -
/// once the owner account and settings row exist, these values are ignored.
/// </summary>
public class SeedOptions
{
    public const string SectionName = "Seed";

    public OwnerOptions Owner { get; set; } = new();
    public RestaurantOptions Restaurant { get; set; } = new();

    public class OwnerOptions
    {
        public string UserName { get; set; } = "owner@localhost";
        public string Email { get; set; } = "owner@localhost";
        public string DisplayName { get; set; } = "Owner";

        /// <summary>
        /// Leave unset only for local development. The seeder falls back to a known
        /// default and logs a warning, which is fine on a dev box and not fine on
        /// the restaurant's machine.
        /// </summary>
        public string? Password { get; set; }
    }

    public class RestaurantOptions
    {
        public string Name { get; set; } = "My Restaurant";
        public string? Address { get; set; }
        public string? Phone { get; set; }
    }
}