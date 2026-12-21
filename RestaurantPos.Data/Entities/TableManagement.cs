namespace RestaurantPos.Data.Entities;

/// <summary>Physical or logical zone of the restaurant (Hall, Garden, Rooftop).</summary>
public class Area
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    /// <summary>Composed with a table's name for display: "G" + "1" => "G1". Uppercase, no whitespace.</summary>
    public string Prefix { get; set; } = "";

    /// <summary>Soft delete. Areas are never hard-deleted.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Left-to-right tab order in the POS.</summary>
    public int SortOrder { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public ICollection<DiningTable> DiningTables { get; set; } = new List<DiningTable>();
    public ICollection<AreaWaiter> AreaWaiters { get; set; } = new List<AreaWaiter>();
}

/// <summary>
/// Named "DiningTable" because TABLE is a reserved SQL keyword.
/// Stores the bare label ("1", "Corner"); display code is Area.Prefix + Name.
/// </summary>
public class DiningTable
{
    public int Id { get; set; }

    public int AreaId { get; set; }

    public string Name { get; set; } = "";

    /// <summary>Soft delete. Tables are never hard-deleted.</summary>
    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public Area Area { get; set; } = null!;
    public ICollection<DiningTableWaiter> TableWaiters { get; set; } = new List<DiningTableWaiter>();
}

/// <summary>
/// Many-to-many between areas and waiters. Pure join table: composite PK, no surrogate id.
/// The database cannot verify WaiterId holds the Waiter role - validate in the service layer.
/// </summary>
public class AreaWaiter
{
    public int AreaId { get; set; }

    /// <summary>ApplicationUser.Id. No navigation property to Identity by convention.</summary>
    public string WaiterId { get; set; } = "";

    public Area Area { get; set; } = null!;
}

/// <summary>
/// Many-to-many between tables and waiters, the same shape as <see cref="AreaWaiter"/>. A table
/// with rows here is served by these waiters; a table with none is served by its area's.
/// </summary>
public class DiningTableWaiter
{
    public int DiningTableId { get; set; }

    /// <summary>ApplicationUser.Id. No navigation property to Identity by convention.</summary>
    public string WaiterId { get; set; } = "";

    public DiningTable DiningTable { get; set; } = null!;
}