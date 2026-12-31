using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Secrets;

namespace TerraScale.Server.Features.Hosting.Outbound;

public sealed class ClientCertificateLease : IDisposable
{
    private ClientCertificates.PoolEntry? entry;

    internal ClientCertificateLease(ClientCertificates.PoolEntry entry)
    {
        this.entry = entry;
    }

    public X509Certificate2 Certificate =>
        Volatile.Read(ref entry)?.Certificate ?? throw new ObjectDisposedException(nameof(ClientCertificateLease));

    public long SecretVersion =>
        Volatile.Read(ref entry)?.Version ?? throw new ObjectDisposedException(nameof(ClientCertificateLease));

    public void Dispose()
    {
        Interlocked.Exchange(ref entry, null)?.Release();
    }
}

public readonly union ClientCertificateResult(ClientCertificateLease, HostFailure);

public sealed class ClientCertificates : IDisposable
{
    public const int DefaultMaxEntries = 256;

    private readonly IAppSecrets secrets;
    private readonly TimeProvider timeProvider;
    private readonly int maxEntries;
    private readonly Lock gate = new();
    private readonly Dictionary<PoolKey, PoolEntry> entries = [];
    private bool disposed;

    public ClientCertificates(IAppSecrets secrets, TimeProvider timeProvider, int maxEntries = DefaultMaxEntries)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        this.secrets = secrets;
        this.timeProvider = timeProvider;
        this.maxEntries = maxEntries;
    }

    public async ValueTask<ClientCertificateResult> LeaseAsync(AppKey key, string secretName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrWhiteSpace(secretName))
        {
            return HostFailure.Invalid("A client certificate secret name is required.");
        }

        if (ct.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        AppSecretResult opened;
        try
        {
            opened = await secrets.OpenAsync(key, secretName, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return HostFailure.Timeout();
        }

        return opened switch
        {
            HostFailure failure => failure,
            AppSecret secret => LeaseFromSecret(key, secretName, secret),
        };
    }

    public void Dispose()
    {
        List<PoolEntry> toDispose = [];
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            foreach (var entry in entries.Values)
            {
                if (entry.MarkRetiredForDisposal())
                {
                    toDispose.Add(entry);
                }
            }

            entries.Clear();
        }

        DisposeEntries(toDispose);
    }

    private ClientCertificateResult LeaseFromSecret(AppKey key, string secretName, AppSecret secret)
    {
        try
        {
            if (secret.Kind != AppSecretKind.Pkcs12)
            {
                return HostFailure.Invalid("The secret must be a PKCS#12 client certificate.");
            }

            var poolKey = new PoolKey(key.ProjectId, key.Name, secret.Preview ? "preview/" + secretName : secretName, secret.Version);
            var now = timeProvider.GetUtcNow();

            if (TryAcquireExisting(poolKey, now, out var existingLease, out var expiredFailure))
            {
                return existingLease is not null ? existingLease : expiredFailure!;
            }

            var loaded = AppCertificate.Load(secret);
            return loaded switch
            {
                HostFailure failure => failure,
                X509Certificate2 certificate => InstallOrReturn(poolKey, certificate, now),
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret.Value);
        }
    }

    private bool TryAcquireExisting(
        PoolKey poolKey,
        DateTimeOffset now,
        out ClientCertificateLease? lease,
        out HostFailure? failure)
    {
        PoolEntry? expired = null;
        lease = null;
        failure = null;

        lock (gate)
        {
            if (disposed)
            {
                failure = HostFailure.Unavailable("The certificate pool is closed.");
                return true;
            }

            if (!entries.TryGetValue(poolKey, out var existing) || existing.Retired)
            {
                return false;
            }

            if (CheckValidity(existing.NotBefore, existing.NotAfter, now) is { } invalid)
            {
                entries.Remove(poolKey);
                if (existing.MarkRetiredForDisposal())
                {
                    expired = existing;
                }

                failure = invalid;
            }
            else
            {
                existing.Acquire(timeProvider.GetTimestamp());
                lease = new ClientCertificateLease(existing);
            }
        }

        expired?.DisposeCertificate();
        return true;
    }

    private ClientCertificateResult InstallOrReturn(PoolKey poolKey, X509Certificate2 certificate, DateTimeOffset now)
    {
        var notBefore = new DateTimeOffset(certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        var notAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        if (CheckValidity(notBefore, notAfter, now) is { } invalid)
        {
            certificate.Dispose();
            return invalid;
        }

        List<PoolEntry> toDispose = [];
        bool disposeCandidate = false;
        ClientCertificateResult result;

        lock (gate)
        {
            if (disposed)
            {
                disposeCandidate = true;
                result = HostFailure.Unavailable("The certificate pool is closed.");
            }
            else if (entries.TryGetValue(poolKey, out var existing) && !existing.Retired)
            {
                disposeCandidate = true;
                existing.Acquire(timeProvider.GetTimestamp());
                result = new ClientCertificateLease(existing);
            }
            else
            {
                var hasNewer = false;
                List<PoolKey> staleKeys = [];
                foreach (var (k, v) in entries)
                {
                    if (k.ProjectId == poolKey.ProjectId
                        && k.AppName == poolKey.AppName
                        && k.SecretName == poolKey.SecretName)
                    {
                        if (k.Version > poolKey.Version)
                        {
                            hasNewer = true;
                        }
                        else if (k.Version < poolKey.Version)
                        {
                            staleKeys.Add(k);
                        }
                    }
                }

                var entry = new PoolEntry(this, poolKey.Version, certificate, notBefore, notAfter, timeProvider.GetTimestamp());
                if (hasNewer)
                {
                    entry.Acquire(timeProvider.GetTimestamp());
                    entry.MarkRetired();
                    result = new ClientCertificateLease(entry);
                }
                else
                {
                    foreach (var staleKey in staleKeys)
                    {
                        if (entries.Remove(staleKey, out var stale) && stale.MarkRetiredForDisposal())
                        {
                            toDispose.Add(stale);
                        }
                    }

                    EvictIfFull(toDispose);
                    entry.Acquire(timeProvider.GetTimestamp());
                    entries[poolKey] = entry;
                    result = new ClientCertificateLease(entry);
                }
            }
        }

        if (disposeCandidate)
        {
            certificate.Dispose();
        }

        DisposeEntries(toDispose);
        return result;
    }

    private void EvictIfFull(List<PoolEntry> toDispose)
    {
        while (entries.Count >= maxEntries)
        {
            PoolKey? victimKey = null;
            PoolEntry? victim = null;
            var victimIdle = false;

            foreach (var (k, v) in entries)
            {
                var isIdle = v.ActiveLeases == 0;
                if (victim is null
                    || (isIdle && !victimIdle)
                    || (isIdle == victimIdle && v.LastUsedTicks < victim.LastUsedTicks))
                {
                    victimKey = k;
                    victim = v;
                    victimIdle = isIdle;
                }
            }

            if (victimKey is null || victim is null)
            {
                break;
            }

            entries.Remove(victimKey.Value);
            if (victim.MarkRetiredForDisposal())
            {
                toDispose.Add(victim);
            }
        }
    }

    private void ReleaseEntry(PoolEntry entry)
    {
        bool shouldDispose;
        lock (gate)
        {
            shouldDispose = entry.ReleaseLocked();
        }

        if (shouldDispose)
        {
            entry.DisposeCertificate();
        }
    }

    private static HostFailure? CheckValidity(DateTimeOffset notBefore, DateTimeOffset notAfter, DateTimeOffset now)
    {
        if (now >= notAfter)
        {
            return HostFailure.Precondition($"The client certificate expired at {notAfter:O}.");
        }

        if (now < notBefore)
        {
            return HostFailure.Precondition($"The client certificate is not valid until {notBefore:O}.");
        }

        return null;
    }

    private static void DisposeEntries(List<PoolEntry> toDispose)
    {
        foreach (var entry in toDispose)
        {
            entry.DisposeCertificate();
        }
    }

    private readonly record struct PoolKey(string ProjectId, string AppName, string SecretName, long Version);

    internal sealed class PoolEntry(
        ClientCertificates owner,
        long version,
        X509Certificate2 certificate,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        long lastUsedTicks)
    {
        private int activeLeases;
        private bool retired;
        private bool certDisposed;

        public long Version { get; } = version;
        public X509Certificate2 Certificate { get; } = certificate;
        public DateTimeOffset NotBefore { get; } = notBefore;
        public DateTimeOffset NotAfter { get; } = notAfter;
        public long LastUsedTicks { get; private set; } = lastUsedTicks;
        public int ActiveLeases => activeLeases;
        public bool Retired => retired;

        public void Acquire(long timestamp)
        {
            activeLeases++;
            LastUsedTicks = timestamp;
        }

        public void MarkRetired()
        {
            retired = true;
        }

        public bool MarkRetiredForDisposal()
        {
            retired = true;
            if (activeLeases == 0 && !certDisposed)
            {
                certDisposed = true;
                return true;
            }

            return false;
        }

        public bool ReleaseLocked()
        {
            if (activeLeases > 0)
            {
                activeLeases--;
            }

            if (retired && activeLeases == 0 && !certDisposed)
            {
                certDisposed = true;
                return true;
            }

            return false;
        }

        public void Release() => owner.ReleaseEntry(this);

        public void DisposeCertificate() => Certificate.Dispose();
    }
}
