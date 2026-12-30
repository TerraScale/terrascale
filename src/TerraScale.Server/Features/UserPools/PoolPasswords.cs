using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.UserPools;

public readonly record struct IdentityHash(HashAlgorithmName Algorithm, int Iterations, byte[] Salt, byte[] Subkey)
{
    public int Work => Algorithm == HashAlgorithmName.SHA1 ? Iterations * ((Subkey.Length + SHA1.HashSizeInBytes - 1) / SHA1.HashSizeInBytes) : Iterations;
}

public readonly record struct PoolLegacyWork(int Sha1, int Sha256, int Sha512)
{
    public bool Any => Sha1 > 0 || Sha256 > 0 || Sha512 > 0;

    public PoolLegacyWork Cover(IdentityHash hash) => hash.Algorithm == HashAlgorithmName.SHA1
        ? this with { Sha1 = Math.Max(Sha1, hash.Work) }
        : hash.Algorithm == HashAlgorithmName.SHA256
            ? this with { Sha256 = Math.Max(Sha256, hash.Work) }
            : this with { Sha512 = Math.Max(Sha512, hash.Work) };

    public bool Covers(PoolLegacyWork other) => Sha1 >= other.Sha1 && Sha256 >= other.Sha256 && Sha512 >= other.Sha512;

    public PoolLegacyWork Without(IdentityHash hash) => hash.Algorithm == HashAlgorithmName.SHA1
        ? this with { Sha1 = Sha1 - hash.Work }
        : hash.Algorithm == HashAlgorithmName.SHA256
            ? this with { Sha256 = Sha256 - hash.Work }
            : this with { Sha512 = Sha512 - hash.Work };
}

public sealed class PoolPasswords : IDisposable
{
    public const int MaxLength = 256;
    public const int MaxImportedLength = 512;
    public const int MaxIterations = 600_000;
    private const int MinIterations = 1_000;
    private const int HeaderSize = 13;
    private const int V2Size = 49;
    private const int V2SaltSize = 16;
    private const int V2Iterations = 1_000;
    private const int MaxDecoded = 512;
    private const string OwnFormat = "$argon2id$v=19$m=65536,t=3,p=1$";

    private static readonly byte[] BurnSalt = new byte[16];
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static readonly int Slots = Math.Clamp(Environment.ProcessorCount, 2, 8);
    private static readonly int SlotsPerProject = Math.Max(2, Slots - 1);

    private readonly PasswordHasher _hasher = new();
    private readonly SemaphoreSlim _derivations = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _workers = new(StringComparer.Ordinal);

    private readonly Lock _warmGate = new();
    private Task<PoolResult<bool>>? _warm;

    public async ValueTask WarmAsync()
    {
        Task<PoolResult<bool>> warm;
        lock (_warmGate)
        {
            warm = _warm ??= Task.Run(() => CheckAsync(null, "-", default, CancellationToken.None).AsTask());
        }

        await warm;
    }

    public static readonly PoolError TooLong = new(400, "password_too_long", $"A password has at most {MaxImportedLength} characters.");

    public static PoolError Busy => new(503, "sign_in_busy", "Too many passwords are being checked right now. Try again.", TimeSpan.FromSeconds(2));

    public static bool IsOwnFormat(string hash) => hash.StartsWith(OwnFormat, StringComparison.Ordinal) && hash.Length <= 128;

    public static IdentityHash? ReadIdentity(string? hash)
    {
        if (hash is not { Length: > 0 and <= MaxDecoded })
        {
            return null;
        }

        Span<byte> bytes = stackalloc byte[MaxDecoded];
        if (!Convert.TryFromBase64String(hash, bytes, out var length) || length < HeaderSize)
        {
            return null;
        }

        if (bytes[0] == 0x00)
        {
            return length == V2Size
                ? new IdentityHash(HashAlgorithmName.SHA1, V2Iterations, bytes.Slice(1, V2SaltSize).ToArray(), bytes[(1 + V2SaltSize)..V2Size].ToArray())
                : null;
        }

        if (bytes[0] != 0x01)
        {
            return null;
        }

        var prf = BinaryPrimitives.ReadUInt32BigEndian(bytes[1..]);
        var iterations = BinaryPrimitives.ReadUInt32BigEndian(bytes[5..]);
        var saltLength = BinaryPrimitives.ReadUInt32BigEndian(bytes[9..]);
        if (prf > 2 || iterations is < MinIterations or > MaxIterations || saltLength is < 16 or > 64)
        {
            return null;
        }

        var subkeyLength = length - HeaderSize - (int)saltLength;
        return subkeyLength < 16 || subkeyLength > (prf == 2 ? 64 : 32)
            ? null
            : new IdentityHash(
                prf switch { 0 => HashAlgorithmName.SHA1, 1 => HashAlgorithmName.SHA256, _ => HashAlgorithmName.SHA512 },
                (int)iterations,
                bytes.Slice(HeaderSize, (int)saltLength).ToArray(),
                bytes.Slice(HeaderSize + (int)saltLength, subkeyLength).ToArray());
    }

    public async ValueTask<PoolResult<string>> HashAsync(string projectId, string password, CancellationToken cancellationToken)
    {
        var workers = Workers(projectId);
        if (!await workers.WaitAsync(Wait, cancellationToken))
        {
            return Busy;
        }

        try
        {
            return await _hasher.HashAsync(password, cancellationToken) switch
            {
                string hash => hash,
                HostingError => Busy,
            };
        }
        finally
        {
            workers.Release();
        }
    }

    public async ValueTask<PoolResult<bool>> VerifyAsync(string projectId, string? stored, string password, PoolLegacyWork legacy, CancellationToken cancellationToken)
    {
        var workers = Workers(projectId);
        if (!await workers.WaitAsync(Wait, cancellationToken))
        {
            return Busy;
        }

        try
        {
            return await CheckAsync(stored, password, legacy, cancellationToken);
        }
        finally
        {
            workers.Release();
        }
    }

    private SemaphoreSlim Workers(string projectId) => _workers.GetOrAdd(projectId, static _ => new SemaphoreSlim(SlotsPerProject));

    private async ValueTask<PoolResult<bool>> CheckAsync(string? stored, string password, PoolLegacyWork legacy, CancellationToken cancellationToken)
    {
        var usable = password.Length is > 0 and <= MaxImportedLength;
        var candidate = usable ? password : "-";
        var identity = ReadIdentity(stored);
        var own = await _hasher.VerifyAsync(stored is not null && identity is null ? stored : string.Empty, candidate, cancellationToken);
        var matched = own switch
        {
            bool verified => verified,
            HostingError => (bool?)null,
        };
        if (matched is null)
        {
            return Busy;
        }

        if (identity is null && !legacy.Any)
        {
            return matched.Value && usable;
        }

        if (!await _derivations.WaitAsync(Wait, cancellationToken))
        {
            return Busy;
        }

        try
        {
            var remaining = legacy;
            if (identity is { } known)
            {
                var derived = Rfc2898DeriveBytes.Pbkdf2(candidate, known.Salt, known.Iterations, known.Algorithm, known.Subkey.Length);
                matched = CryptographicOperations.FixedTimeEquals(derived, known.Subkey);
                remaining = legacy.Without(known);
            }

            Burn(candidate, remaining.Sha1, HashAlgorithmName.SHA1);
            Burn(candidate, remaining.Sha256, HashAlgorithmName.SHA256);
            Burn(candidate, remaining.Sha512, HashAlgorithmName.SHA512);
            return matched.Value && usable;
        }
        finally
        {
            _derivations.Release();
        }
    }

    public static string? Problem(string? password, int minLength, string? email, string? username)
    {
        if (password is null || password.Length < minLength || password.Length > MaxLength || string.IsNullOrWhiteSpace(password))
        {
            return $"Use {minLength} to {MaxLength} characters.";
        }

        if (password.Equals(email, StringComparison.OrdinalIgnoreCase) || password.Equals(username, StringComparison.OrdinalIgnoreCase))
        {
            return "The password must not be the email or the username.";
        }

        var step = password[1] - password[0];
        for (var i = 2; step is >= -1 and <= 1 && i < password.Length; i++)
        {
            if (password[i] - password[i - 1] != step)
            {
                return null;
            }
        }

        return step is < -1 or > 1 ? null : "The password must not be one repeated character or a simple sequence.";
    }

    public void Dispose()
    {
        _hasher.Dispose();
        _derivations.Dispose();
    }

    private static void Burn(string password, int iterations, HashAlgorithmName algorithm)
    {
        if (iterations > 0)
        {
            _ = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), BurnSalt, iterations, algorithm, SHA1.HashSizeInBytes);
        }
    }
}
