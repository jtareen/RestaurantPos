using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RestaurantPos.Web.Services.Licensing;

/// <summary>
/// The signed contents of a license. Quetech's LicenseTool writes it; the app only ever reads it.
/// Property names must stay in step with the tool's copy of this record.
/// </summary>
public sealed record LicenseData
{
    /// <summary>Quetech's reference, e.g. QT-2026-0007. Quoted on invoices and support calls.</summary>
    public required string LicenseId { get; init; }

    /// <summary>The legal customer, as on the agreement.</summary>
    public required string Customer { get; init; }

    /// <summary>The site the license covers.</summary>
    public required string Restaurant { get; init; }

    /// <summary>The PC this license is bound to. See <see cref="Licensing.MachineCode"/>.</summary>
    public required string MachineCode { get; init; }

    public required DateOnly IssuedOn { get; init; }

    /// <summary>Last day of the paid year, inclusive.</summary>
    public required DateOnly ValidUntil { get; init; }

    /// <summary>
    /// Builds released after this date refuse to run on this license. Null means the same as
    /// <see cref="ValidUntil"/>, which is right for an annual license with maintenance included.
    /// </summary>
    public DateOnly? UpdatesUntil { get; init; }

    /// <summary>Days after <see cref="ValidUntil"/> during which everything keeps working.</summary>
    public int GraceDays { get; init; } = 15;

    [JsonIgnore]
    public DateOnly EffectiveUpdatesUntil => UpdatesUntil ?? ValidUntil;

    [JsonIgnore]
    public DateOnly GraceEndsOn => ValidUntil.AddDays(GraceDays);
}

public sealed class LicenseFormatException(string message) : Exception(message);

/// <summary>
/// A .rplic file: the payload exactly as it was signed, and the signature over those bytes.
/// Signing the raw bytes rather than re-serialised JSON means no canonicalisation rules to get
/// wrong: the app verifies precisely what the tool signed. Info is a human-readable summary for
/// whoever opens the file in Notepad, and is never trusted.
/// </summary>
internal sealed record LicenseEnvelope(int Format, string Payload, string Signature, string? Info);

internal static class LicenseVerifier
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Verifies the signature against Quetech's public key and returns the contents. Says nothing
    /// about dates or which machine; <see cref="LicenseService"/> decides what they mean.
    /// </summary>
    public static LicenseData Read(string fileText)
    {
        if (LicensePublicKey.SubjectPublicKeyInfo.StartsWith("PASTE", StringComparison.Ordinal))
        {
            throw new LicenseFormatException("This build has no license key configured. Contact Quetech.");
        }

        LicenseEnvelope? envelope;

        try
        {
            envelope = JsonSerializer.Deserialize<LicenseEnvelope>(fileText, Json);
        }
        catch (JsonException)
        {
            throw new LicenseFormatException("That is not a RestaurantPos license file.");
        }

        if (envelope is null || envelope.Format != 1
            || string.IsNullOrEmpty(envelope.Payload) || string.IsNullOrEmpty(envelope.Signature))
        {
            throw new LicenseFormatException("That is not a RestaurantPos license file.");
        }

        byte[] payload;
        byte[] signature;

        try
        {
            payload = Convert.FromBase64String(envelope.Payload);
            signature = Convert.FromBase64String(envelope.Signature);
        }
        catch (FormatException)
        {
            throw new LicenseFormatException("The license file is damaged.");
        }

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(LicensePublicKey.SubjectPublicKeyInfo), out _);

        if (!ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256))
        {
            throw new LicenseFormatException("This license was not issued by Quetech, or it has been altered.");
        }

        try
        {
            return JsonSerializer.Deserialize<LicenseData>(payload, Json)
                ?? throw new LicenseFormatException("The license file is empty.");
        }
        catch (JsonException)
        {
            throw new LicenseFormatException("The license file is from an incompatible version.");
        }
    }
}
