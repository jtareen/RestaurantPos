using Microsoft.AspNetCore.Identity;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Web.Services;

/// <summary>
/// Write-side operations on waiter accounts. Every method takes an id rather
/// than an entity: callers get their ApplicationUser from UserSearchService,
/// which uses a short-lived factory context, so that instance is detached.
///
/// Every method also opens its own scope for UserManager. The app's scoped
/// context lives as long as the Blazor circuit, and FindByIdAsync answers from
/// that context's cache before the database, so a user loaded earlier in the
/// tab came back stale once their row had changed elsewhere (a wrong PIN on
/// their phone, another owner device). Saving that copy failed the
/// concurrency check. A fresh scope reads the row as it is now.
/// </summary>
public partial class UserAdminService(
    IServiceScopeFactory scopes,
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

        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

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
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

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
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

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

        // Rotating the stamp invalidates the old cookie, so a PIN reset
        // actually ends the previous session instead of leaving it live.
        // UpdateSecurityStampAsync saves the whole user, so the new PIN and the
        // sign-out land in one write: both or neither, never a reset reported
        // as done while the old session lives on.
        return await users.UpdateSecurityStampAsync(user);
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
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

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
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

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

        // Deactivating should end the shift immediately, not whenever the
        // waiter's cookie happens to expire. Same single write as a PIN reset.
        return active
            ? await users.UpdateAsync(user)
            : await users.UpdateSecurityStampAsync(user);
    }

    // ---- managers ----

    /// <summary>
    /// Creates a manager. Unlike a waiter, a manager signs in with a username and password on the
    /// owner's sign-in page, so the password here is real.
    /// </summary>
    public async Task<IdentityResult> CreateManagerAsync(
        string displayName, string userName, string password)
    {
        var name = displayName.Trim();
        var login = userName.Trim();

        if (ValidateManager(name, login) is { } invalid)
        {
            return invalid;
        }

        if (!IsValidPassword(password))
        {
            return Fail("InvalidPassword", "Password must be at least 6 characters.");
        }

        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        // Waiters sign in with their code as username, so a collision with one is possible and
        // has to be caught before the unique index does.
        if (await users.FindByNameAsync(login) is not null)
        {
            return Fail("DuplicateUserName", $"{login} is already taken.");
        }

        var user = new ApplicationUser
        {
            UserName = login,
            // Same derivation as the owner's profile: nothing here sends mail.
            Email = $"{login.ToLowerInvariant()}@localhost",
            EmailConfirmed = true,
            DisplayName = name
        };

        var result = await users.CreateAsync(user, password);
        if (!result.Succeeded)
        {
            return result;
        }

        // Rolled back rather than left as an account with no role, which could sign in and
        // reach nothing, and would block the username from being reused.
        result = await users.AddToRoleAsync(user, Roles.Manager);
        if (!result.Succeeded)
        {
            await users.DeleteAsync(user);
            return result;
        }

        return IdentityResult.Success;
    }

    /// <summary>Renames a manager and/or changes their username.</summary>
    public async Task<IdentityResult> UpdateManagerAsync(
        string userId, string displayName, string userName)
    {
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        var user = await users.FindByIdAsync(userId);
        if (user is null)
        {
            return ManagerNotFound();
        }

        var name = displayName.Trim();
        var login = userName.Trim();

        if (ValidateManager(name, login) is { } invalid)
        {
            return invalid;
        }

        if (!string.Equals(login, user.UserName, StringComparison.OrdinalIgnoreCase))
        {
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

        user.DisplayName = name;

        return await users.UpdateAsync(user);
    }

    /// <summary>Sets a new password for a manager, signing out any existing sessions.</summary>
    public async Task<IdentityResult> ResetPasswordAsync(string userId, string password)
    {
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        var user = await users.FindByIdAsync(userId);
        if (user is null)
        {
            return ManagerNotFound();
        }

        if (!IsValidPassword(password))
        {
            return Fail("InvalidPassword", "Password must be at least 6 characters.");
        }

        // The owner is resetting it, so there is no old password to check against. A reset
        // token is how Identity does that without one; nothing is emailed.
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var result = await users.ResetPasswordAsync(user, token, password);

        // ResetPasswordAsync already rotates the stamp; doing it explicitly keeps the guarantee
        // visible here, as ResetPinAsync does.
        if (result.Succeeded)
        {
            await users.UpdateSecurityStampAsync(user);
        }

        return result;
    }

    // ---- helpers ----

    private static bool IsValidPassword(string password) => password.Length >= 6;

    private static IdentityResult? ValidateManager(string name, string login)
    {
        if (name.Length == 0)
        {
            return Fail("NameRequired", "Enter a name.");
        }

        if (!UserNamePattern().IsMatch(login))
        {
            return Fail("InvalidUserName",
                "Username must be 3-32 characters: letters, numbers, dot, dash or underscore.");
        }

        return null;
    }

    private static IdentityResult ManagerNotFound() =>
        Fail("UserNotFound", "That manager no longer exists.");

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