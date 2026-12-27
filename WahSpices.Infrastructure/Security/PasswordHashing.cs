using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace WahSpices.Infrastructure.Security;

/// <summary>
/// One password hasher for customers AND admins: Argon2id (OWASP 2024 baseline: m = 19 MiB, t = 2, p = 1).
/// Stored in the standard PHC string format so the parameters travel with the hash:
///   $argon2id$v=19$m=19456,t=2,p=1$&lt;salt b64&gt;$&lt;hash b64&gt;
///
/// Legacy hashes still verify, so nobody is locked out:
///   • customers: PBKDF2-SHA256 100k (base64 of 16-byte salt + 32-byte hash)
///   • admins:    BCrypt ($2a$/$2b$/$2y$)
/// After a successful login call <see cref="NeedsRehash"/> and store <see cref="Hash"/> — accounts move to
/// Argon2id silently on their next sign-in.
/// </summary>
public static class PasswordHashing
{
    // OWASP Password Storage Cheat Sheet: Argon2id, 19 MiB, 2 iterations, 1 lane.
    private const int MemoryKib = 19456;
    private const int Iterations = 2;
    private const int Parallelism = 1;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const string Prefix = "$argon2id$";

    // Each Argon2 run allocates ~19 MB. Cap concurrent hashes so a burst of logins can't exhaust a small host's RAM
    // (rate limiting + proof-of-work already throttle per client; this protects the process as a whole).
    private static readonly SemaphoreSlim Gate = new(Math.Max(2, Environment.ProcessorCount), Math.Max(2, Environment.ProcessorCount));

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(password, salt, MemoryKib, Iterations, Parallelism, HashBytes);
        return $"{Prefix}v=19$m={MemoryKib},t={Iterations},p={Parallelism}${B64(salt)}${B64(hash)}";
    }

    public static bool Verify(string? password, string? stored)
    {
        if (string.IsNullOrEmpty(stored) || password == null) return false;
        try
        {
            if (stored.StartsWith(Prefix, StringComparison.Ordinal)) return VerifyArgon2(password, stored);
            if (stored.StartsWith("$2", StringComparison.Ordinal)) return BCrypt.Net.BCrypt.Verify(password, stored);
            return VerifyLegacyPbkdf2(password, stored);
        }
        catch { return false; }
    }

    /// <summary>True when the stored hash is not Argon2id with the current parameters.</summary>
    public static bool NeedsRehash(string? stored) =>
        string.IsNullOrEmpty(stored)
        || !stored.StartsWith($"{Prefix}v=19$m={MemoryKib},t={Iterations},p={Parallelism}$", StringComparison.Ordinal);

    /// <summary>A real hash of a random value — verify against it when the account doesn't exist (same timing).</summary>
    public static readonly string Dummy = Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));

    // ── internals ──────────────────────────────────────────────────────────

    private static bool VerifyArgon2(string password, string stored)
    {
        // $argon2id$v=19$m=19456,t=2,p=1$salt$hash  →  ["", "argon2id", "v=19", "m=..,t=..,p=..", salt, hash]
        var parts = stored.Split('$');
        if (parts.Length != 6 || parts[2] != "v=19") return false;
        int m = 0, t = 0, p = 0;
        foreach (var kv in parts[3].Split(','))
        {
            var pair = kv.Split('=');
            if (pair.Length != 2 || !int.TryParse(pair[1], out var v)) return false;
            switch (pair[0]) { case "m": m = v; break; case "t": t = v; break; case "p": p = v; break; }
        }
        // sanity bounds — a tampered row must not make us allocate gigabytes
        if (m is < 8 or > 262144 || t is < 1 or > 10 || p is < 1 or > 8) return false;
        var salt = FromB64(parts[4]);
        var expected = FromB64(parts[5]);
        if (salt.Length < 8 || expected.Length is < 16 or > 64) return false;
        var actual = Derive(password, salt, m, t, p, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static bool VerifyLegacyPbkdf2(string password, string stored)
    {
        var combined = Convert.FromBase64String(stored);
        if (combined.Length != 48) return false;
        var computed = Rfc2898DeriveBytes.Pbkdf2(password, combined[..16], 100_000, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(combined[16..], computed);
    }

    private static byte[] Derive(string password, byte[] salt, int memoryKib, int iterations, int parallelism, int length)
    {
        Gate.Wait();
        try
        {
            using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
            {
                Salt = salt, MemorySize = memoryKib, Iterations = iterations, DegreeOfParallelism = parallelism,
            };
            return argon.GetBytes(length);
        }
        finally { Gate.Release(); }
    }

    // PHC strings use unpadded standard base64
    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=');
    private static byte[] FromB64(string s) => Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
}
