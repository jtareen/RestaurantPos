using System.Reflection;

namespace RestaurantPos.Web.Services.Common;

/// <summary>
/// The version shown under the product name, in the header and on the sign-in pages. Stamped
/// into the assembly by <c>build.ps1</c> (<c>-p:Version=...</c>).
/// </summary>
public static class ProductVersion
{
    /// <summary>Ready to show, such as "v1.1.1".</summary>
    public static string Label { get; } = $"v{Read()}";

    private static string Read()
    {
        var assembly = typeof(ProductVersion).Assembly;

        // The build appends "+" and the commit hash, which means nothing to a restaurant.
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                   ?.InformationalVersion.Split('+')[0]
               ?? assembly.GetName().Version?.ToString(3)
               ?? "0.0.0";
    }
}
