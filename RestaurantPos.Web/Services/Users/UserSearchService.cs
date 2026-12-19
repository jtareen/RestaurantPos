using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Identity;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Users;

/// <summary>
/// Read-side queries for users. Kept separate from UserAdminService, which
/// handles writes through UserManager. Reads go straight to the database so
/// filtering, sorting and paging all happen in PostgreSQL.
/// </summary>
public sealed class UserSearchService(IDbContextFactory<AppDbContext> factory)
{
    /// <summary>Loads one user for display. No tracking, own context.</summary>
    public async Task<ApplicationUser?> GetProfileAsync(
        string userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, ct);
    }

    public async Task<PagedResult<ApplicationUser>> SearchWaitersAsync(
        string? term,
        int page,
        int pageSize,
        string? sortBy = null,
        bool descending = false,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var roleId = await db.Roles
            .Where(r => r.Name == "Waiter")
            .Select(r => r.Id)
            .FirstOrDefaultAsync(ct);

        if (roleId is null)
        {
            return PagedResult<ApplicationUser>.Empty;
        }

        var query =
            from user in db.Users
            join userRole in db.UserRoles on user.Id equals userRole.UserId
            where userRole.RoleId == roleId
            select user;

        if (!string.IsNullOrWhiteSpace(term))
        {
            var pattern = $"%{term.Trim()}%";

            // ILike is Npgsql's case-insensitive LIKE. It translates to real
            // SQL ILIKE, so a pg_trgm GIN index can serve it — unlike
            // ToLower().Contains(), which forces a sequential scan.
            query = query.Where(u =>
                (u.DisplayName != null && EF.Functions.ILike(u.DisplayName, pattern)) ||
                (u.WaiterCode != null && EF.Functions.ILike(u.WaiterCode, pattern)));
        }

        var total = await query.CountAsync(ct);

        // Whitelist rather than reflection: sortBy comes from the browser, so
        // it's untrusted input and must only ever select a known column.
        IOrderedQueryable<ApplicationUser> ordered = (sortBy, descending) switch
        {
            ("code", false) => query.OrderBy(u => u.WaiterCode),
            ("code", true) => query.OrderByDescending(u => u.WaiterCode),
            ("status", false) => query.OrderBy(u => u.IsActive).ThenBy(u => u.DisplayName),
            ("status", true) => query.OrderByDescending(u => u.IsActive).ThenBy(u => u.DisplayName),
            (_, true) => query.OrderByDescending(u => u.DisplayName),
            _ => query.OrderBy(u => u.DisplayName)
        };

        var items = await ordered
            .ThenBy(u => u.Id)          // stable tiebreak so paging can't repeat a row
            .Skip(page * pageSize)
            .Take(pageSize)
            .AsNoTracking()
            .ToListAsync(ct);

        return new PagedResult<ApplicationUser>(items, total);
    }

    /// <summary>Same shape as <see cref="SearchWaitersAsync"/>, for the Manager role.</summary>
    public async Task<PagedResult<ApplicationUser>> SearchManagersAsync(
        string? term,
        int page,
        int pageSize,
        string? sortBy = null,
        bool descending = false,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var roleId = await db.Roles
            .Where(r => r.Name == Roles.Manager)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(ct);

        if (roleId is null)
        {
            return PagedResult<ApplicationUser>.Empty;
        }

        var query =
            from user in db.Users
            join userRole in db.UserRoles on user.Id equals userRole.UserId
            where userRole.RoleId == roleId
            select user;

        if (!string.IsNullOrWhiteSpace(term))
        {
            var pattern = $"%{term.Trim()}%";

            query = query.Where(u =>
                (u.DisplayName != null && EF.Functions.ILike(u.DisplayName, pattern)) ||
                (u.UserName != null && EF.Functions.ILike(u.UserName, pattern)));
        }

        var total = await query.CountAsync(ct);

        // Whitelist rather than reflection: sortBy comes from the browser.
        IOrderedQueryable<ApplicationUser> ordered = (sortBy, descending) switch
        {
            ("username", false) => query.OrderBy(u => u.UserName),
            ("username", true) => query.OrderByDescending(u => u.UserName),
            ("status", false) => query.OrderBy(u => u.IsActive).ThenBy(u => u.DisplayName),
            ("status", true) => query.OrderByDescending(u => u.IsActive).ThenBy(u => u.DisplayName),
            (_, true) => query.OrderByDescending(u => u.DisplayName),
            _ => query.OrderBy(u => u.DisplayName)
        };

        var items = await ordered
            .ThenBy(u => u.Id)          // stable tiebreak so paging can't repeat a row
            .Skip(page * pageSize)
            .Take(pageSize)
            .AsNoTracking()
            .ToListAsync(ct);

        return new PagedResult<ApplicationUser>(items, total);
    }
}