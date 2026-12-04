using System.Security.Cryptography;
using System.Text;
using Geralt;

namespace TerraScale.Server.Infrastructure;

public sealed class CryptoService(ServerConfig config)
{
    private const int ArgonIterations = 3;
    private const int ArgonMemoryBytes = 64 * 1024 * 1024;

    public string HashPassword(string password)
    {
        Span<char> hash = stackalloc char[Argon2id.MaxHashSize];
        Argon2id.ComputeHash(hash, Encoding.UTF8.GetBytes(password), ArgonIterations, ArgonMemoryBytes);
        var nullIndex = hash.IndexOf('\0');
        return nullIndex >= 0 ? new string(hash[..nullIndex]) : new string(hash);
    }

    public bool VerifyPassword(string hash, string password)
    {
        if (string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(password))
        {
            return false;
        }
        return Argon2id.VerifyHash(hash, Encoding.UTF8.GetBytes(password));
    }

    public string GenerateSecretToken(string prefix)
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return $"{prefix}_{Convert.ToHexStringLower(bytes)}";
    }

    public string HashToken(string token)
    {
        var input = Encoding.UTF8.GetBytes(token);
        var mac = HMACSHA256.HashData(config.MasterKey, input);
        return Convert.ToHexStringLower(mac);
    }
}
