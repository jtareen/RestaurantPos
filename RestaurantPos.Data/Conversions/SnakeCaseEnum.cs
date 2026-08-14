using System.Text;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace RestaurantPos.Data.Conversions;

/// <summary>
/// Converts a PascalCase CLR name to snake_case. DineIn -> dine_in, KgG -> kg_g.
/// </summary>
public static class SnakeCase
{
    public static string From(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;

        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// Persists an enum as its snake_case name. Enums are stored as varchar rather than
/// native Postgres enums so that adding a value later is a check-constraint edit
/// instead of an ALTER TYPE.
/// </summary>
public sealed class SnakeCaseEnumConverter<TEnum> : ValueConverter<TEnum, string>
    where TEnum : struct, Enum
{
    public SnakeCaseEnumConverter()
        : base(
            v => SnakeCase.From(v.ToString()!),
            s => Parse(s))
    { }

    private static TEnum Parse(string s)
    {
        foreach (var value in Enum.GetValues<TEnum>())
        {
            if (SnakeCase.From(value.ToString()!) == s) return value;
        }
        throw new InvalidOperationException(
            $"'{s}' is not a valid {typeof(TEnum).Name} value. " +
            $"Expected one of: {string.Join(", ", EnumSql.Values<TEnum>())}.");
    }
}

/// <summary>
/// Builds check-constraint SQL from the same conversion the value converter uses,
/// so the allowed database values can never drift from the CLR enum.
/// </summary>
public static class EnumSql
{
    public static IEnumerable<string> Values<TEnum>() where TEnum : struct, Enum
        => Enum.GetValues<TEnum>().Select(v => SnakeCase.From(v.ToString()!));

    /// <summary>Produces: column IN ('a','b','c')</summary>
    public static string In<TEnum>(string column) where TEnum : struct, Enum
        => $"{column} IN ({string.Join(", ", Values<TEnum>().Select(v => $"'{v}'"))})";

    /// <summary>Longest snake_case name, used to size the varchar column.</summary>
    public static int MaxLength<TEnum>() where TEnum : struct, Enum
        => Values<TEnum>().Max(v => v.Length);
}