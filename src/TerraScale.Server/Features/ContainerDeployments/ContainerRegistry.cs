using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using TerraScale.Server.Features.Billing;

namespace TerraScale.Server.Features.ContainerDeployments;

public sealed record RegistryTag(string Tag, string Digest, long SizeBytes);

public sealed record RegistrySummary(string Repository, long StoredBytes, long LimitBytes, IReadOnlyList<RegistryTag> Tags);

internal sealed class ContainerRegistry : IDisposable
{
    internal const long DefaultMinFreeBytes = 5L * 1024 * 1024 * 1024;
    internal const string MinFreeBytesVariable = "TS_CONTAINER_REGISTRY_MIN_FREE_BYTES";

    private readonly string directory;
    private readonly string host;
    private readonly long limit;
    private readonly long minFreeBytes;
    private readonly FileStream writer;
    private readonly SemaphoreSlim hashGate = new(1, 1);
    private readonly ConcurrentDictionary<string, ImageRepository> repositories = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> projectBytes = new(StringComparer.Ordinal);

    private ContainerRegistry(string directory, string host, long limit, long minFreeBytes, StorageMeter? storageMeter)
    {
        this.directory = directory;
        this.host = host;
        this.limit = limit;
        this.minFreeBytes = minFreeBytes;
        Directory.CreateDirectory(directory);
        writer = File.Open(Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        storageMeter?.SetRegistryBytesProvider(StoredBytesForProject);
    }

    internal static void Register(IServiceCollection services, bool containers)
    {
        var root = Environment.GetEnvironmentVariable("TS_CONTAINER_REGISTRY_DIR")?.Trim();
        var hostname = Environment.GetEnvironmentVariable("TS_CONTAINER_REGISTRY_HOST")?.Trim();
        var capacity = Environment.GetEnvironmentVariable("TS_CONTAINER_REGISTRY_MAX_BYTES")?.Trim();
        var freeFloor = Environment.GetEnvironmentVariable(MinFreeBytesVariable)?.Trim();
        if (string.IsNullOrEmpty(root) && string.IsNullOrEmpty(hostname) && string.IsNullOrEmpty(capacity))
        {
            return;
        }

        long max = 4L << 30;
        long minFree = DefaultMinFreeBytes;
        if (!containers || string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root)
            || string.IsNullOrEmpty(hostname) || hostname.Contains('/') || !ContainerAllowlist.IsRepository(hostname + "/ts/registry")
            || (!string.IsNullOrEmpty(capacity) && (!long.TryParse(capacity, NumberStyles.None, CultureInfo.InvariantCulture, out max) || max < 1))
            || (!string.IsNullOrEmpty(freeFloor) && (!long.TryParse(freeFloor, NumberStyles.None, CultureInfo.InvariantCulture, out minFree) || minFree < 0)))
        {
            throw new InvalidOperationException("Enable container releases, set TS_CONTAINER_REGISTRY_DIR to a dedicated absolute directory and TS_CONTAINER_REGISTRY_HOST to a registry host. TS_CONTAINER_REGISTRY_MAX_BYTES must be positive and TS_CONTAINER_REGISTRY_MIN_FREE_BYTES must be non-negative.");
        }

        services.AddSingleton(provider => new ContainerRegistry(
            Path.Combine(root, "v1"),
            hostname,
            max,
            minFree,
            provider.GetService<StorageMeter>()));
    }

    internal long MinFreeBytes => minFreeBytes;

    internal bool HasDiskSpace(long additionalBytes)
    {
        try
        {
            var available = new DriveInfo(directory).AvailableFreeSpace;
            return available >= minFreeBytes && available - minFreeBytes >= additionalBytes;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal long StoredBytesForProject(string projectId)
    {
        if (projectBytes.TryGetValue(projectId, out var cached))
        {
            return cached;
        }

        var computed = ComputeProjectStoredBytes(projectId);
        projectBytes[projectId] = computed;
        return computed;
    }

    internal void InvalidateProjectBytes(string projectId) => projectBytes.TryRemove(projectId, out _);

    private long ComputeProjectStoredBytes(string projectId)
    {
        var projectDir = Path.Combine(directory, projectId);
        if (!Directory.Exists(projectDir))
        {
            return 0;
        }

        long total = 0;
        try
        {
            foreach (var serviceDir in Directory.EnumerateDirectories(projectDir))
            {
                foreach (var file in new DirectoryInfo(serviceDir).EnumerateFiles())
                {
                    if (file.Name.StartsWith("b-", StringComparison.Ordinal)
                        || file.Name.StartsWith("m-", StringComparison.Ordinal)
                        || file.Name.StartsWith("u-", StringComparison.Ordinal))
                    {
                        total += file.Length;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return total;
        }

        return total;
    }

    internal ImageRepository? Open(AllowedContainer entry)
    {
        var name = $"ts/{entry.ProjectId.ToLowerInvariant()}/{entry.Service}";
        if (entry.Repository != $"{host}/{name}" || !ImageRepository.ValidProject(entry.ProjectId.ToLowerInvariant()))
        {
            return null;
        }

        return repositories.GetOrAdd(
            name,
            _ => new ImageRepository(
                Path.Combine(directory, entry.ProjectId, entry.Service),
                entry.Repository,
                entry.ProjectId,
                limit,
                this));
    }

    internal bool Hosts(AllowedContainer entry) =>
        string.Equals(entry.Repository, $"{host}/ts/{entry.ProjectId.ToLowerInvariant()}/{entry.Service}", StringComparison.Ordinal);

    internal async Task<string> ComputeDigestThrottledAsync(FileStream stream, CancellationToken ct)
    {
        await hashGate.WaitAsync(ct);
        try
        {
            stream.Position = 0;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                long processed = 0;
                long nextYield = 16L * 1024 * 1024;
                int read;
                while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    processed += read;
                    if (processed >= nextYield)
                    {
                        nextYield += 16L * 1024 * 1024;
                        await Task.Yield();
                    }
                }

                return "sha256:" + Convert.ToHexStringLower(hasher.GetHashAndReset());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            hashGate.Release();
        }
    }

    public void Dispose()
    {
        hashGate.Dispose();
        writer.Dispose();
    }
}

internal sealed partial class ImageRepository(
    string root,
    string repository,
    string projectId,
    long limit,
    ContainerRegistry registry)
{
    private const int MaximumObjects = 8192;
    private const int MaximumUploads = 16;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(10);
    private readonly Lock gate = new();
    private readonly HashSet<string> busy = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> imageSizes = new(StringComparer.Ordinal);
    private long occupied;
    private long stored;
    private int objects;
    private int uploads;
    private DateTimeOffset? swept;

    internal static bool ValidProject(string id) => ProjectPattern().IsMatch(id);
    internal static bool IsDigest(string value) => DigestPattern().IsMatch(value);

    internal string Blob(string digest) => Path.Combine(root, "b-" + digest[7..]);
    private string Upload(string id) => Path.Combine(root, "u-" + id);
    private string Manifest(string digest) => Path.Combine(root, "m-" + digest[7..]);
    private string Tag(string tag) => Path.Combine(root, "t-" + tag);

    internal bool HasManifest(string digest) => IsDigest(digest) && File.Exists(Manifest(digest));

    internal RegistrySummary Summary(DateTimeOffset now)
    {
        Sweep(now, force: false);
        var tags = new List<RegistryTag>();
        List<(string Name, string Digest)> entries = [];
        long currentStored;
        lock (gate)
        {
            currentStored = stored;
            if (Directory.Exists(root))
            {
                foreach (var file in Directory.EnumerateFiles(root, "t-*"))
                {
                    try
                    {
                        entries.Add((Path.GetFileName(file)[2..], File.ReadAllText(file).Trim()));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }

        foreach (var (tagName, digest) in entries)
        {
            long size;
            lock (gate)
            {
                if (!imageSizes.TryGetValue(digest, out size))
                {
                    size = -1;
                }
            }

            if (size < 0)
            {
                if (Describe(digest) is not { } image)
                {
                    continue;
                }

                size = image.Size;
                lock (gate)
                {
                    imageSizes[digest] = size;
                }
            }

            tags.Add(new RegistryTag(tagName, digest, size));
        }

        tags.Sort(static (a, b) => string.CompareOrdinal(a.Tag, b.Tag));
        return new RegistrySummary(repository, currentStored, limit, tags);
    }

    internal void Sweep(DateTimeOffset now, bool force = false)
    {
        HashSet<string> activeUploads;
        lock (gate)
        {
            if (!force && swept is { } last && now - last < SweepInterval)
            {
                return;
            }

            swept = now;
            activeUploads = new HashSet<string>(busy, StringComparer.Ordinal);
        }

        Directory.CreateDirectory(root);
        var files = new DirectoryInfo(root).GetFiles();
        var expired = now.UtcDateTime.AddDays(-1);
        var tagged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file.Name.StartsWith("t-", StringComparison.Ordinal))
            {
                try
                {
                    var target = File.ReadAllText(file.FullName).Trim();
                    if (IsDigest(target))
                    {
                        tagged.Add("m-" + target[7..]);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        var pruneManifests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file.Name.StartsWith("m-", StringComparison.Ordinal)
                && file.LastWriteTimeUtc < expired
                && !tagged.Contains(file.Name))
            {
                pruneManifests.Add(file.Name);
            }
        }

        HashSet<string>? used = null;
        if (files.Any(f => f.Name.StartsWith("b-", StringComparison.Ordinal) && f.LastWriteTimeUtc < expired))
        {
            used = new(StringComparer.Ordinal);
            foreach (var file in files.Where(f => f.Name.StartsWith("m-", StringComparison.Ordinal) && !pruneManifests.Contains(f.Name)))
            {
                try
                {
                    if (Parse(File.ReadAllBytes(file.FullName)) is not { } image)
                    {
                        continue;
                    }

                    foreach (var item in image.Parts)
                    {
                        used.Add("b-" + item.Digest[7..]);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        var deletedAny = false;
        long nextOccupied = 0;
        long nextStored = 0;
        int nextUploads = 0;
        int nextObjects = 0;
        foreach (var file in files)
        {
            var isUpload = file.Name.StartsWith("u-", StringComparison.Ordinal);
            var isBlob = file.Name.StartsWith("b-", StringComparison.Ordinal);
            var isManifest = file.Name.StartsWith("m-", StringComparison.Ordinal);
            var isTemp = file.Name.StartsWith("tmp-", StringComparison.Ordinal);
            var uploadId = isUpload ? file.Name[2..] : null;
            var isBusyUpload = uploadId is not null && activeUploads.Contains(uploadId);

            if (!isBusyUpload && (isTemp
                || (isManifest && pruneManifests.Contains(file.Name))
                || (file.LastWriteTimeUtc < expired && (isUpload || (isBlob && used is not null && !used.Contains(file.Name))))))
            {
                try
                {
                    file.Delete();
                    deletedAny = true;
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            nextObjects++;
            if (isUpload)
            {
                nextUploads++;
                nextOccupied += file.Length;
            }
            else if (isBlob || isManifest)
            {
                nextStored += file.Length;
                nextOccupied += file.Length;
            }
        }

        lock (gate)
        {
            if (busy.Count == 0 || activeUploads.SetEquals(busy))
            {
                occupied = nextOccupied;
                stored = nextStored;
                uploads = nextUploads;
                objects = nextObjects;
            }

            imageSizes.Clear();
        }

        if (deletedAny)
        {
            registry.InvalidateProjectBytes(projectId);
        }
    }

    internal string? Start(DateTimeOffset now)
    {
        if (!registry.HasDiskSpace(0))
        {
            return null;
        }

        Sweep(now, force: false);
        lock (gate)
        {
            if (uploads >= MaximumUploads || objects >= MaximumObjects)
            {
                return null;
            }

            var id = Guid.NewGuid().ToString("N");
            File.Open(Upload(id), FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
            uploads++;
            objects++;
            return id;
        }
    }

    internal long? Offset(string id, bool cancel, DateTimeOffset now)
    {
        Sweep(now, force: false);
        lock (gate)
        {
            if (!Guid.TryParseExact(id, "N", out _) || busy.Contains(id) || new FileInfo(Upload(id)) is not { Exists: true } file)
            {
                return null;
            }

            var size = file.Length;
            if (cancel)
            {
                Discard(file.FullName, size);
            }

            return size;
        }
    }

    private void Discard(string path, long length)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        occupied = Math.Max(0, occupied - length);
        uploads = Math.Max(0, uploads - 1);
        objects = Math.Max(0, objects - 1);
        registry.InvalidateProjectBytes(projectId);
    }

    internal async ValueTask<UploadOutcome> AppendAsync(
        string id,
        HttpRequest request,
        string? digest,
        string ownerId,
        BillingStore? billing,
        DateTimeOffset now,
        CancellationToken ct)
    {
        long start;
        long? expectedChunkLength;
        lock (gate)
        {
            if (!Guid.TryParseExact(id, "N", out _) || busy.Contains(id) || new FileInfo(Upload(id)) is not { Exists: true } file)
            {
                return RegistryFailure.UnknownUpload;
            }

            start = file.Length;
            if (!TryParseRange(request, start, out expectedChunkLength))
            {
                return new WrongOffset(start);
            }

            busy.Add(id);
        }

        var path = Upload(id);
        try
        {
            var length = start;
            var reserved = 0L;
            List<StorageReservation> reservations = [];
            await using (var output = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                output.Position = start;
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                var complete = false;
                try
                {
                    int read;
                    while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
                    {
                        if (expectedChunkLength is { } expected && read > expected - (length - start))
                        {
                            return new WrongOffset(start);
                        }

                        if (!registry.HasDiskSpace(read))
                        {
                            return RegistryFailure.DiskFull;
                        }

                        if (billing is not null)
                        {
                            var quota = await billing.ReserveStorageAsync(ownerId, projectId, read, 0, ct);
                            if (quota is StorageReservation reservation)
                            {
                                reservations.Add(reservation);
                            }
                            else
                            {
                                return RegistryFailure.QuotaExceeded;
                            }
                        }

                        lock (gate)
                        {
                            if (read > limit - occupied)
                            {
                                return RegistryFailure.Full;
                            }

                            occupied += read;
                            reserved += read;
                        }

                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                        length += read;
                    }

                    if (expectedChunkLength is { } expectedLength && length - start != expectedLength)
                    {
                        return new WrongOffset(start);
                    }

                    if (digest is not null)
                    {
                        var actual = await registry.ComputeDigestThrottledAsync(output, ct);
                        if (digest != actual)
                        {
                            await output.DisposeAsync();
                            lock (gate)
                            {
                                Discard(path, length);
                            }

                            complete = true;
                            return RegistryFailure.Digest;
                        }
                    }

                    complete = true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    if (!complete)
                    {
                        try
                        {
                            output.SetLength(start);
                        }
                        finally
                        {
                            lock (gate)
                            {
                                occupied = Math.Max(0, occupied - reserved);
                            }
                        }
                    }

                    registry.InvalidateProjectBytes(projectId);
                    billing?.InvalidateProjectStorageQuota(ownerId, projectId);
                    foreach (var reservation in reservations)
                    {
                        reservation.Dispose();
                    }
                }
            }

            if (digest is not null)
            {
                var deduplicated = false;
                lock (gate)
                {
                    var blob = Blob(digest);
                    if (File.Exists(blob))
                    {
                        Discard(path, length);
                        File.SetLastWriteTimeUtc(blob, now.UtcDateTime);
                        deduplicated = true;
                    }
                    else
                    {
                        File.Move(path, blob);
                        File.SetLastWriteTimeUtc(blob, now.UtcDateTime);
                        uploads = Math.Max(0, uploads - 1);
                        stored += length;
                    }
                }

                registry.InvalidateProjectBytes(projectId);
                if (deduplicated)
                {
                    billing?.InvalidateProjectStorageQuota(ownerId, projectId);
                }
            }
            else
            {
                registry.InvalidateProjectBytes(projectId);
            }

            return new Uploaded(length);
        }
        finally
        {
            lock (gate)
            {
                busy.Remove(id);
            }
        }
    }

    internal bool HasDiskSpace(long bytes) => registry.HasDiskSpace(bytes);

    internal void InvalidateBytes() => registry.InvalidateProjectBytes(projectId);

    private static bool TryParseRange(HttpRequest request, long offset, out long? expectedLength)
    {
        expectedLength = null;
        if (!request.Headers.TryGetValue("Content-Range", out var range))
        {
            return true;
        }

        var parts = range.ToString().Split('-');
        if (parts.Length != 2
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var end)
            || start != offset
            || end < start
            || end - start == long.MaxValue)
        {
            return false;
        }

        var chunkLength = end - start + 1;
        if (request.ContentLength is { } contentLength && contentLength != chunkLength)
        {
            return false;
        }

        expectedLength = chunkLength;
        return true;
    }

    [GeneratedRegex("^[0-9a-hjkmnp-tv-z]{26}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectPattern();

    [GeneratedRegex("^sha256:[0-9a-f]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DigestPattern();
}

internal readonly record struct Uploaded(long Length);
internal readonly record struct WrongOffset(long Offset);
internal readonly union UploadOutcome(Uploaded, WrongOffset, RegistryFailure);
