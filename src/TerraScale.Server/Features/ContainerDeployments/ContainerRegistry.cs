using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace TerraScale.Server.Features.ContainerDeployments;

public sealed record RegistryTag(string Tag, string Digest, long SizeBytes);

public sealed record RegistrySummary(string Repository, long StoredBytes, long LimitBytes, IReadOnlyList<RegistryTag> Tags);

internal sealed class ContainerRegistry : IDisposable
{
    private readonly string directory;
    private readonly string host;
    private readonly long limit;
    private readonly FileStream writer;
    private readonly ConcurrentDictionary<string, ImageRepository> repositories = new(StringComparer.Ordinal);

    private ContainerRegistry(string directory, string host, long limit)
    {
        this.directory = directory;
        this.host = host;
        this.limit = limit;
        Directory.CreateDirectory(directory);
        writer = File.Open(Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal static void Register(IServiceCollection services, bool containers)
    {
        var root = Environment.GetEnvironmentVariable("TS_CONTAINER_REGISTRY_DIR")?.Trim();
        var hostname = Environment.GetEnvironmentVariable("TS_CONTAINER_REGISTRY_HOST")?.Trim();
        var capacity = Environment.GetEnvironmentVariable("TS_CONTAINER_REGISTRY_MAX_BYTES")?.Trim();
        if (string.IsNullOrEmpty(root) && string.IsNullOrEmpty(hostname) && string.IsNullOrEmpty(capacity))
        {
            return;
        }

        long max = 4L << 30;
        if (!containers || string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root)
            || string.IsNullOrEmpty(hostname) || hostname.Contains('/') || !ContainerAllowlist.IsRepository(hostname + "/ts/registry")
            || (!string.IsNullOrEmpty(capacity) && (!long.TryParse(capacity, NumberStyles.None, CultureInfo.InvariantCulture, out max) || max < 1)))
        {
            throw new InvalidOperationException("Enable container releases, set TS_CONTAINER_REGISTRY_DIR to a dedicated absolute directory and TS_CONTAINER_REGISTRY_HOST to a registry host. TS_CONTAINER_REGISTRY_MAX_BYTES must be positive.");
        }

        services.AddSingleton(_ => new ContainerRegistry(Path.Combine(root, "v1"), hostname, max));
    }

    internal ImageRepository? Open(AllowedContainer entry)
    {
        var name = $"ts/{entry.ProjectId.ToLowerInvariant()}/{entry.Service}";
        if (entry.Repository != $"{host}/{name}" || !ImageRepository.ValidProject(entry.ProjectId.ToLowerInvariant()))
        {
            return null;
        }

        return repositories.GetOrAdd(name, _ => new ImageRepository(Path.Combine(directory, entry.ProjectId, entry.Service), entry.Repository, limit));
    }

    internal bool Hosts(AllowedContainer entry) =>
        string.Equals(entry.Repository, $"{host}/ts/{entry.ProjectId.ToLowerInvariant()}/{entry.Service}", StringComparison.Ordinal);

    public void Dispose() => writer.Dispose();
}

internal sealed partial class ImageRepository(string root, string repository, long limit)
{
    private const int MaximumObjects = 8192;
    private const int MaximumUploads = 16;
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
        lock (gate)
        {
            Sweep(now);
            var tags = new List<RegistryTag>();
            foreach (var file in Directory.EnumerateFiles(root, "t-*"))
            {
                var digest = File.ReadAllText(file);
                if (!imageSizes.TryGetValue(digest, out var size))
                {
                    if (Describe(digest) is not { } image)
                    {
                        continue;
                    }
                    imageSizes[digest] = size = image.Size;
                }
                tags.Add(new RegistryTag(Path.GetFileName(file)[2..], digest, size));
            }

            tags.Sort(static (a, b) => string.CompareOrdinal(a.Tag, b.Tag));
            return new RegistrySummary(repository, stored, limit, tags);
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        if (swept is { } last && (now - last < TimeSpan.FromHours(1) || busy.Count != 0))
        {
            return;
        }

        Directory.CreateDirectory(root);
        var files = new DirectoryInfo(root).GetFiles();
        var expired = now.UtcDateTime.AddDays(-1);
        var tagged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file.Name.StartsWith("t-", StringComparison.Ordinal))
            {
                var target = File.ReadAllText(file.FullName).Trim();
                if (IsDigest(target))
                {
                    tagged.Add("m-" + target[7..]);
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
                if (Parse(File.ReadAllBytes(file.FullName)) is not { } image)
                {
                    used = null;
                    break;
                }
                foreach (var item in image.Parts)
                {
                    used.Add("b-" + item.Digest[7..]);
                }
            }
        }

        imageSizes.Clear();
        occupied = stored = uploads = objects = 0;
        foreach (var file in files)
        {
            var upload = file.Name.StartsWith("u-", StringComparison.Ordinal);
            var blob = file.Name.StartsWith("b-", StringComparison.Ordinal);
            var manifest = file.Name.StartsWith("m-", StringComparison.Ordinal);
            if (file.Name.StartsWith("tmp-", StringComparison.Ordinal)
                || (manifest && pruneManifests.Contains(file.Name))
                || (file.LastWriteTimeUtc < expired && (upload || (blob && used is not null && !used.Contains(file.Name)))))
            {
                file.Delete();
                continue;
            }

            objects++;
            if (upload)
            {
                uploads++;
                occupied += file.Length;
            }
            else if (blob || manifest)
            {
                stored += file.Length;
                occupied += file.Length;
            }
        }

        swept = now;
    }

    internal string? Start(DateTimeOffset now)
    {
        lock (gate)
        {
            Sweep(now);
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
        lock (gate)
        {
            Sweep(now);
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
        File.Delete(path);
        occupied -= length;
        uploads--;
        objects--;
    }

    internal async ValueTask<UploadOutcome> AppendAsync(string id, HttpRequest request, string? digest, DateTimeOffset now, CancellationToken ct)
    {
        long start;
        long? expectedChunkLength;
        lock (gate)
        {
            if (Offset(id, false, now) is not { } offset)
            {
                return RegistryFailure.UnknownUpload;
            }

            start = offset;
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
            await using (var output = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous))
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
                        output.Position = 0;
                        var hash = await SHA256.HashDataAsync(output, ct);
                        if (digest != "sha256:" + Convert.ToHexStringLower(hash))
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
                                occupied -= reserved;
                            }
                        }
                    }
                }
            }

            if (digest is not null)
            {
                lock (gate)
                {
                    var blob = Blob(digest);
                    if (File.Exists(blob))
                    {
                        Discard(path, length);
                        File.SetLastWriteTimeUtc(blob, now.UtcDateTime);
                    }
                    else
                    {
                        File.Move(path, blob);
                        uploads--;
                        stored += length;
                    }
                }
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
