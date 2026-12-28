using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace CaddyManager.Core;

/// <summary>bcrypt hashing. Used for UI users and for Caddy basic-auth accounts (Caddy accepts bcrypt).</summary>
public static class Passwords
{
    public static string Hash(string password) => BCrypt.Net.BCrypt.HashPassword(password, workFactor: 12);

    /// <summary>
    /// Argon2id in the form and with the cost of `caddy hash-password --algorithm argon2id` (46 MiB, 1 pass, 1 lane;
    /// one of the parameter sets OWASP recommends). For Caddy basic-auth accounts only.
    /// </summary>
    public static string HashArgon2id(string password)
    {
        const int memoryKb = 46 * 1024;
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = new byte[32];
        var argon = new Argon2BytesGenerator();
        argon.Init(new Argon2Parameters.Builder(Argon2Parameters.Argon2id).WithVersion(Argon2Parameters.Version13)
            .WithMemoryAsKB(memoryKb).WithIterations(1).WithParallelism(1).WithSalt(salt).Build());
        argon.GenerateBytes(Encoding.UTF8.GetBytes(password), key);
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=');
        return $"$argon2id$v=19$m={memoryKb},t=1,p=1${B64(salt)}${B64(key)}";
    }

    public static bool Verify(string password, string hash)
    {
        try { return BCrypt.Net.BCrypt.Verify(password, hash); }
        catch { return false; }
    }
}
