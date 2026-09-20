namespace RestaurantPos.Web.Services.Licensing;

/// <summary>
/// Quetech's license-signing public key (ECDSA P-256, SubjectPublicKeyInfo, base64).
///
/// Public on purpose: it can only check a signature, never make one. Paste the value printed by
/// "licensetool keygen" here once. Never change it afterwards, because every license already
/// issued was signed by the matching private key and would stop verifying.
/// </summary>
internal static class LicensePublicKey
{
    public const string SubjectPublicKeyInfo = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAErq2uZIegCZXbPH+IPXV46DabkX8ZZK9eE3aOpxuY87sUcV+tCxqWbCFobHxYCvmvStMjwPxLeqyvp6xQpcprqA==";
}
