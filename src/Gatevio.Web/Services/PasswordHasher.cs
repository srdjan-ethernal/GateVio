using System.Security.Cryptography;

namespace Gatevio.Web.Services;

/// <summary>
/// PBKDF2-SHA256 with a per-user random salt. Implemented on the BCL rather than
/// pulled from a package so the dependency surface of a product that stores no
/// personal data stays as small as it claims to be.
/// </summary>
public static class PasswordHasher
{
    const int SaltBytes = 16;
    const int KeyBytes = 32;
    const int Iterations = 210_000;   // OWASP guidance for PBKDF2-HMAC-SHA256

    public static (string Hash, string Salt) Create(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        return (Convert.ToBase64String(Derive(password, salt)), Convert.ToBase64String(salt));
    }

    public static bool Verify(string password, string hashBase64, string saltBase64)
    {
        if (string.IsNullOrEmpty(hashBase64) || string.IsNullOrEmpty(saltBase64)) return false;

        byte[] expected, salt;
        try
        {
            expected = Convert.FromBase64String(hashBase64);
            salt = Convert.FromBase64String(saltBase64);
        }
        catch (FormatException) { return false; }

        // Fixed-time compare: a length-dependent early exit would leak the hash.
        return CryptographicOperations.FixedTimeEquals(Derive(password, salt), expected);
    }

    static byte[] Derive(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
}
