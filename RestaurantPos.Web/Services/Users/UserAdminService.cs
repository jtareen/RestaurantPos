using Microsoft.AspNetCore.Identity;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Web.Services;

/// <summary>
/// Write-side operations on waiter accounts. Every method takes an id rather
/// than an entity: callers get their ApplicationUser from UserSearchService,
/// which uses a short-lived factory context, so that instance is detached.
/// Handing it to UserManager would collide with whatever the circuit-scoped
/// context is already tracking. Re-loading here keeps one instance in one
/// context.
/// </summary>
public partial class UserAdminService(
    UserManager<ApplicationUser> users,
    IPasswordHasher<ApplicationUser> hasher)
{
    public async Task<IdentityResult> CreateWaiterAsync(
        string displayName, string waiterCode, string pin)
    {
        var name = displayName.Trim();
        var code = Normalize(waiterCode);

        if (Validate(name, code, pin) is { } invalid)
        {
            return invalid;
        }

        if (await users.FindByNameAsync(code) is not null)
        {
            return Fail("DuplicateWaiterCode", $"Code {code} is already in use.");
        }

        var user = new ApplicationUser
        {
            UserName = code,          // waiters log in by PIN, so code-as-username is fine
            WaiterCode = code,
            DisplayName = name,
            EmailConfirmed = true
        };

        // The password is never used — waiters authenticate by PIN — but
        // Identity requires one, so it's random and discarded.
        var result = await users.CreateAsync(user, Guid.NewGuid().ToString("N") + "aA1!");
        if (!result.Succeeded)
        {
            return result;
        }

        // From here on, any failure leaves a half-built account behind, so
        // each step rolls the user back rather than leaving an orphan that
        // blocks the code from being reused.
        user.PinHash = hasher.HashPassword(user, pin);

        result = await users.UpdateAsync(user);
        if (!result.Succeeded)
        {
            await users.DeleteAsync(user);
            return result;
        }

        result = await users.AddToRoleAsync(user, "Waiter");
        if (!result.Succeeded)
        {
            await users.DeleteAsync(user);
            return result;
        }

        return IdentityResult.Success;
    }

    /// <summary>Renames a waiter and/or changes their code.</summary>
    public async Task<IdentityResult> UpdateWaiterAsync(
        string userId, string displayName, string waiterCode)
    {
        var user = await users.FindByIdAsync(userId);
        if (user is null)
        {
            return NotFound();
        }

        var name = displayName.Trim();
        var code = Normalize(waiterCode);

        if (name.Length == 0)
        {
            return Fail("NameRequired", "Enter a name.");
        }

        if (code.Length == 0)
        {
            return Fail("CodeRequired", "Enter a code.");
        }

        if (!string.Equals(code, user.WaiterCode, StringComparison.Ordinal))
        {
            var existing = await users.FindByNameAsync(code);
            if (existing is not null && existing.Id != user.Id)
            {
                return Fail("DuplicateWaiterCode", $"Code {code} is already in use.");
            }

            // UserName and WaiterCode are kept in sync — sign-in looks up by
            // UserName, so changing one without the other breaks login.
            var renamed = await users.SetUserNameAsync(user, code);
            if (!renamed.Succeeded)
            {
                return renamed;
            }

            user.WaiterCode = code;
        }

        user.DisplayName = name;

        return await users.UpdateAsync(user);
    }

    /// <summary>Sets a new PIN, signing out any existing sessions.</summary>
    public async Task<IdentityResult> ResetPinAsync(string userId, string pin)
    {
        var user = await users.FindByIdAsync(userId);
        if (user is null)
        {
            return NotFound();
        }

        if (!IsValidPin(pin))
        {
            return Fail("InvalidPin", "PIN must be exactly 4 digits.");
        }

        user.PinHash = hasher.HashPassword(user, pin);

        var result = await users.UpdateAsync(user);

        // Rotating the stamp invalidates the old cookie, so a PIN reset
        // actually ends the previous session instead of leaving it live.
        if (result.Succeeded)
        {
            await users.UpdateSecurityStampAsync(user);
        }

        return result;
    }

    /// <summary>
    /// Updates the signed-in owner's own display name and username.
    ///
    /// Email is derived rather than entered: nothing in this app sends mail,
    /// so a free-text email field would look meaningful while being inert.
    /// Keeping it as username@localhost means Identity has the column it
    /// needs and there is no second thing to keep in sync by hand.
    /// </summary>
    public async Task<IdentityResult> UpdateOwnProfileAsync(
        string userId, string displayName, string userName)
    {
        var user = await users.FindByIdAsync(userId);
        if (user is null)
        {
            return NotFound();
        }

        var name = displayName.Trim();
        var login = userName.Trim();

        if (name.Length == 0)
        {
            return Fail("NameRequired", "Enter a display name.");
        }

        if (!UserNamePattern().IsMatch(login))
        {
            return Fail("InvalidUserName",
                "Username must be 3-32 characters: letters, numbers, dot, dash or underscore.");
        }

        user.DisplayName = name;

        if (!string.Equals(login, user.UserName, StringComparison.OrdinalIgnoreCase))
        {
            // Waiters sign in with their code as username, so a collision here
            // is possible and has to be caught before the unique index does.
            var existing = await users.FindByNameAsync(login);
            if (existing is not null && existing.Id != user.Id)
            {
                return Fail("DuplicateUserName", $"{login} is already taken.");
            }

            var renamed = await users.SetUserNameAsync(user, login);
            if (!renamed.Succeeded)
            {
                return renamed;
            }

            // SetEmailAsync clears EmailConfirmed, and nothing here can send a
            // confirmation link, so it goes straight back to true.
            var mailed = await users.SetEmailAsync(user, $"{login.ToLowerInvariant()}@localhost");
            if (!mailed.Succeeded)
            {
                return mailed;
            }

            user.EmailConfirmed = true;
        }

        return await users.UpdateAsync(user);
    }

    /// <summary>Activates or deactivates a waiter. One method, both directions.</summary>
    public async Task<IdentityResult> SetActiveAsync(string userId, bool active)
    {
        var user = await users.FindByIdAsync(userId);
        if (user is null)
        {
            return NotFound();
        }

        if (user.IsActive == active)
        {
            return IdentityResult.Success;
        }

        user.IsActive = active;

        var result = await users.UpdateAsync(user);

        // Deactivating should end the shift immediately, not whenever the
        // waiter's cookie happens to expire.
        if (result.Succeeded && !active)
        {
            await users.UpdateSecurityStampAsync(user);
        }

        return result;
    }

    // ---- helpers ----

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9._-]{3,32}$")]
    private static partial System.Text.RegularExpressions.Regex UserNamePattern();

    private static string Normalize(string code) =>
        code.Trim().ToUpperInvariant();

    private static bool IsValidPin(string pin) =>
        pin.Length == 4 && pin.All(char.IsAsciiDigit);

    private static IdentityResult? Validate(string name, string code, string pin)
    {
        if (name.Length == 0)
        {
            return Fail("NameRequired", "Enter a name.");
        }

        if (code.Length == 0)
        {
            return Fail("CodeRequired", "Enter a code.");
        }

        if (!IsValidPin(pin))
        {
            return Fail("InvalidPin", "PIN must be exactly 4 digits.");
        }

        return null;
    }

    private static IdentityResult NotFound() =>
        Fail("UserNotFound", "That waiter no longer exists.");

    private static IdentityResult Fail(string code, string description) =>
        IdentityResult.Failed(new IdentityError { Code = code, Description = description });
}