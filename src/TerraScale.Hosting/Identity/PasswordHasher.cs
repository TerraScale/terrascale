using System.Text;
using Geralt;

namespace TerraScale.Hosting;

public readonly union PasswordHashResult(string, HostingError);

public readonly union PasswordCheckResult(bool, HostingError);

public sealed class PasswordHasher : IDisposable
{
    private const int ArgonIterations = 3;
    private const int ArgonMemoryBytes = 64 * 1024 * 1024;
    private const string ArgonPrefix = "$argon2id$";
    private const string DummyPassword = "terrascale-timing-equalizer";

    private static readonly TimeSpan PasswordGateWait = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _passwordGate = new(Math.Clamp(Environment.ProcessorCount, 2, 8));
    private readonly Lazy<string> _dummyHash = new(() => ComputeHash(DummyPassword), LazyThreadSafetyMode.ExecutionAndPublication);

    public async ValueTask<PasswordHashResult> HashAsync(string password, CancellationToken ct)
    {
        if (!await _passwordGate.WaitAsync(PasswordGateWait, ct))
        {
            return HostingError.Busy();
        }

        try
        {
            return ComputeHash(password);
        }
        finally
        {
            _passwordGate.Release();
        }
    }

    public async ValueTask<PasswordCheckResult> VerifyAsync(string hash, string password, CancellationToken ct)
    {
        if (!await _passwordGate.WaitAsync(PasswordGateWait, ct))
        {
            return HostingError.Busy();
        }

        try
        {
            if (!IsWellFormedHash(hash) || password.Length == 0)
            {
                VerifyCore(_dummyHash.Value, password.Length == 0 ? DummyPassword : password);
                return false;
            }

            return VerifyCore(hash, password);
        }
        finally
        {
            _passwordGate.Release();
        }
    }

    public void Dispose() => _passwordGate.Dispose();

    private static string ComputeHash(string password)
    {
        Span<char> hash = stackalloc char[Argon2id.HashSize];
        Argon2id.ComputeHash(hash, Encoding.UTF8.GetBytes(password), ArgonIterations, ArgonMemoryBytes);
        return new string(hash.TrimEnd('\0'));
    }

    private static bool IsWellFormedHash(string hash) =>
        hash.Length is > 0 and <= Argon2id.HashSize && hash.StartsWith(ArgonPrefix, StringComparison.Ordinal);

    private static bool VerifyCore(string hash, string password)
    {
        Span<char> padded = stackalloc char[Argon2id.HashSize];
        padded.Clear();
        hash.CopyTo(padded);
        return Argon2id.VerifyHash(padded, Encoding.UTF8.GetBytes(password));
    }
}
