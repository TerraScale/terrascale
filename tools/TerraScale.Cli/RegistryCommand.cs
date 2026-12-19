using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal static class RegistryCommand
{
    private const int ChunkBytes = 8 * 1024 * 1024;
    private const int MaxManifestBytes = 2 * 1024 * 1024;
    private const string OciManifest = "application/vnd.oci.image.manifest.v1+json";
    private const string DockerManifest = "application/vnd.docker.distribution.manifest.v2+json";
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdef");

    internal static int Help()
    {
        Console.WriteLine("""
            ts registry push SERVICE OCI_LAYOUT_DIRECTORY [--tag TAG] [--json]
            ts registry list SERVICE [--json]

            push uploads a single-platform OCI or Docker v2 image from an OCI layout
            directory to the project registry. The tag defaults to latest. Deploy the
            printed REPOSITORY@sha256:DIGEST with ts container deploy.
            Set TS_API_URL, TS_PROJECT_ID and TS_OWNER_TOKEN.
            """);
        return 0;
    }

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args is [_] or [_, "help" or "--help" or "-h"])
        {
            return Help();
        }

        var action = args[1];
        if (action is not ("push" or "list"))
        {
            return Program.Error("Check the arguments. Run ts registry help.", args.Contains("--json", StringComparer.Ordinal), "invalid_arguments");
        }

        var positionals = new List<string>(2);
        string? tag = null;
        var json = false;
        for (var i = 2; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h")
            {
                return Help();
            }

            if (!arg.StartsWith('-'))
            {
                positionals.Add(arg);
                continue;
            }

            Program.SplitOption(arg, out var flag, out var inlineValue);
            if (flag == "--json" && inlineValue is null && !json)
            {
                json = true;
                continue;
            }

            if (action == "push" && flag == "--tag" && tag is null)
            {
                if (inlineValue is not null)
                {
                    if (inlineValue.Length == 0)
                    {
                        return Program.Error("Option '--tag' requires a value. Run ts registry help.", args.Contains("--json", StringComparer.Ordinal));
                    }
                    tag = inlineValue;
                    continue;
                }
                if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                {
                    tag = args[++i];
                    continue;
                }
            }

            return Program.Error($"Check argument '{arg}'. Run ts registry help.", args.Contains("--json", StringComparer.Ordinal));
        }

        var expectedPositionals = action == "push" ? 2 : 1;
        if (positionals.Count != expectedPositionals)
        {
            return Program.Error("Check the arguments. Run ts registry help.", json);
        }

        var service = positionals[0];
        var directory = action == "push" ? positionals[1] : null;
        var resolvedTag = tag ?? "latest";
        if (!ValidService(service) || !ValidTag(resolvedTag) || directory is { } d && string.IsNullOrWhiteSpace(d))
        {
            return Program.Error("Check the arguments. Run ts registry help.", json);
        }

        if (!Program.TryReadRemote(out var endpoint, out var project, out var token, owner: true))
        {
            return Program.Error("Set TS_API_URL (HTTPS or loopback HTTP), TS_PROJECT_ID and TS_OWNER_TOKEN.", json, "configuration");
        }

        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromMinutes(5),
        };
        var session = new Session(http, endpoint, token);
        try
        {
            return directory is not null
                ? await PushAsync(session, project, service, directory, resolvedTag, json, ct)
                : await ListAsync(session, project, service, json, ct);
        }
        catch (RegistryException error)
        {
            return Program.Error(error.Message, json, error.Code);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or FormatException or KeyNotFoundException)
        {
            return Program.Error("Could not read the OCI layout or registry response. Check the files and try again.", json, "invalid_layout");
        }
        catch (HttpRequestException error)
        {
            return Program.Error($"The registry request failed: {error.Message}", json, "network_error");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Program.Error("The registry request timed out.", json, "timeout");
        }
    }

    private static async Task<JsonDocument> SummaryAsync(Session session, string project, string service, CancellationToken ct)
    {
        var baseText = session.Endpoint.GetLeftPart(UriPartial.Path);
        var baseUri = new Uri(baseText.EndsWith('/') ? baseText : baseText + "/");
        var uri = new Uri(baseUri, $"projects/{Uri.EscapeDataString(project)}/containers/{service}/registry");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await session.SendAsync(request, ct);
        await EnsureAsync(response, HttpStatusCode.OK, ct);
        var body = await response.Content.ReadAsByteArrayAsync(ct);
        return JsonDocument.Parse(body);
    }

    private static async Task<int> ListAsync(Session session, string project, string service, bool json, CancellationToken ct)
    {
        using var document = await SummaryAsync(session, project, service, ct);
        var root = document.RootElement;
        if (json)
        {
            var buffer = new ArrayBufferWriter<byte>(512);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                root.WriteTo(writer);
            }
            Console.Out.WriteLine(Encoding.UTF8.GetString(buffer.WrittenSpan));
            return 0;
        }

        var repository = root.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.String ? repo.GetString()! : "";
        Console.WriteLine($"{repository}  {Bytes(Number(root, "storedBytes"))} of {Bytes(Number(root, "limitBytes"))} stored");
        if (!root.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array || tags.GetArrayLength() == 0)
        {
            Console.WriteLine("No tags. Run ts registry push SERVICE OCI_LAYOUT_DIRECTORY.");
            return 0;
        }
        foreach (var entry in tags.EnumerateArray())
        {
            var tag = entry.TryGetProperty("tag", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
            var digest = entry.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "";
            Console.WriteLine($"{tag}  {repository}@{digest}  {Bytes(Number(entry, "sizeBytes"))}");
        }
        return 0;
    }

    private static async Task<int> PushAsync(Session session, string project, string service, string directory, string tag, bool json, CancellationToken ct)
    {
        using var summary = await SummaryAsync(session, project, service, ct);
        var destination = summary.RootElement.GetProperty("repository").GetString();
        var repositoryPath = $"ts/{project.ToLowerInvariant()}/{service}";
        if (!ValidRepository(repositoryPath) || destination is null || !destination.EndsWith("/" + repositoryPath, StringComparison.Ordinal))
        {
            throw new RegistryException("The service has no matching TerraScale registry repository.");
        }
        var repository = new Uri(session.Endpoint, $"/v2/{repositoryPath}/");

        var image = await ImageLayout.ReadAsync(directory, ct);
        var present = new bool[image.Blobs.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, present.Length), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (index, cancel) => present[index] = await BlobExistsAsync(session, repository, image.Blobs[index], cancel));
        var uploaded = 0L;
        var skipped = 0;
        for (var index = 0; index < image.Blobs.Count; index++)
        {
            var blob = image.Blobs[index];
            if (present[index])
            {
                skipped++;
                Console.Error.WriteLine($"{blob.Digest[7..19]}  present");
                continue;
            }
            await UploadBlobAsync(session, repository, blob, ct);
            uploaded += blob.Size;
            Console.Error.WriteLine($"{blob.Digest[7..19]}  uploaded {Bytes(blob.Size)}");
        }

        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(repository, $"manifests/{tag}"))
        {
            Content = new ByteArrayContent(image.Manifest),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(image.ManifestMediaType);
        using var response = await session.SendAsync(request, ct);
        await EnsureAsync(response, HttpStatusCode.Created, ct);
        if (!response.Headers.TryGetValues("Docker-Content-Digest", out var values)
            || !string.Equals(values.FirstOrDefault(), image.ManifestDigest, StringComparison.Ordinal))
        {
            throw new RegistryException($"The registry did not confirm the expected manifest {image.ManifestDigest}.");
        }

        var reference = $"{destination}@{image.ManifestDigest}";
        Console.Error.WriteLine($"Pushed {tag}: {image.Blobs.Count - skipped} blobs uploaded ({Bytes(uploaded)}), {skipped} already present.");
        Console.WriteLine(json
            ? JsonSerializer.Serialize(new
            {
                repository = destination,
                tag,
                digest = image.ManifestDigest,
                reference,
                uploadedBlobs = image.Blobs.Count - skipped,
                skippedBlobs = skipped,
                uploadedBytes = uploaded,
            }, HostingJson.Options)
            : reference);
        return 0;
    }

    private static async Task<bool> BlobExistsAsync(Session session, Uri repository, Blob blob, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, new Uri(repository, $"blobs/{blob.Digest}"));
        using var response = await session.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        await EnsureAsync(response, HttpStatusCode.OK, ct);
        if (response.Content.Headers.ContentLength is { } length && length != blob.Size)
        {
            throw new RegistryException($"The registry reports {blob.Digest} with {length} bytes, expected {blob.Size}.");
        }
        return true;
    }

    private static async Task UploadBlobAsync(Session session, Uri repository, Blob blob, CancellationToken ct)
    {
        Uri location;
        using (var start = new HttpRequestMessage(HttpMethod.Post, new Uri(repository, "blobs/uploads/")))
        {
            start.Content = new ByteArrayContent([]);
            using var response = await session.SendAsync(start, ct);
            await EnsureAsync(response, HttpStatusCode.Accepted, ct);
            location = session.Location(response);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        var completed = false;
        try
        {
            await using var stream = new FileStream(blob.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var offset = 0L;
            while (offset < blob.Size)
            {
                var want = (int)Math.Min(ChunkBytes, blob.Size - offset);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, want), ct);
                hash.AppendData(buffer, 0, want);
                using var patch = new HttpRequestMessage(HttpMethod.Patch, location)
                {
                    Content = new ByteArrayContent(buffer, 0, want),
                };
                patch.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                patch.Content.Headers.ContentLength = want;
                patch.Content.Headers.TryAddWithoutValidation("Content-Range", string.Create(CultureInfo.InvariantCulture, $"{offset}-{offset + want - 1}"));
                using var response = await session.SendAsync(patch, ct);
                await EnsureAsync(response, HttpStatusCode.Accepted, ct);
                location = session.Location(response);
                offset += want;
            }
            if (stream.Length != blob.Size || "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset()) != blob.Digest)
            {
                throw new RegistryException($"{blob.Path} does not match its digest {blob.Digest}. Rebuild the image layout and push again.");
            }

            var builder = new UriBuilder(location);
            var digest = "digest=" + Uri.EscapeDataString(blob.Digest);
            builder.Query = builder.Query.Length > 1 ? builder.Query[1..] + "&" + digest : digest;
            using var finish = new HttpRequestMessage(HttpMethod.Put, builder.Uri) { Content = new ByteArrayContent([]) };
            finish.Content.Headers.ContentLength = 0;
            using var done = await session.SendAsync(finish, ct);
            await EnsureAsync(done, HttpStatusCode.Created, ct);
            completed = true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (!completed)
            {
                await CancelUploadAsync(session, location);
            }
        }
    }

    private static async Task CancelUploadAsync(Session session, Uri location)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var cancel = new HttpRequestMessage(HttpMethod.Delete, location);
            using var response = await session.SendAsync(cancel, timeout.Token);
        }
        catch (Exception)
        {
        }
    }

    private static async Task EnsureAsync(HttpResponseMessage response, HttpStatusCode expected, CancellationToken ct)
    {
        if (response.StatusCode == expected)
        {
            return;
        }
        var status = (int)response.StatusCode;
        var detail = "";
        try
        {
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            if (body.Length is > 0 and <= 65536)
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors)
                    && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
                    && errors[0].ValueKind == JsonValueKind.Object && errors[0].TryGetProperty("message", out var message)
                    && message.ValueKind == JsonValueKind.String)
                {
                    detail = message.GetString()!;
                }
                else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var plain)
                    && plain.ValueKind == JsonValueKind.String)
                {
                    detail = plain.GetString()!;
                }
            }
        }
        catch (JsonException)
        {
        }
        detail = new string(detail.Take(300).Where(c => !char.IsControl(c)).ToArray());
        throw new RegistryException(status switch
        {
            401 or 403 => $"The registry refused the owner session ({status}). Check TS_OWNER_TOKEN and TS_PROJECT_ID.",
            _ when detail.Length > 0 => $"The registry returned {status}: {detail}",
            _ => $"The registry returned {status}.",
        }, status is 401 or 403 ? "unauthorized" : "registry_error");
    }

    private static long Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;

    private static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.0} GiB"),
        >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.0} MiB"),
        >= 1L << 10 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 10):0.0} KiB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
    };

    internal static bool ValidService(string service) =>
        service != "usage" && service.Length is > 0 and <= 32 && char.IsAsciiLetterLower(service[0]) && char.IsAsciiLetterOrDigit(service[^1])
            && service.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-');

    private static bool ValidTag(string tag) =>
        tag.Length is > 0 and <= 128 && (char.IsAsciiLetterOrDigit(tag[0]) || tag[0] == '_')
            && tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    private static bool ValidRepository(string path) =>
        path.Split('/').All(part => part.Length > 0 && char.IsAsciiLetterOrDigit(part[0]) && char.IsAsciiLetterOrDigit(part[^1])
            && part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.'));

    internal static bool ValidDigest(string? digest) =>
        digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal) && digest.AsSpan(7).IndexOfAnyExcept(HexDigits) < 0;

    private sealed class Session(HttpClient http, Uri endpoint, string token)
    {
        public Uri Endpoint { get; } = endpoint;

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!SameOrigin(request.RequestUri!))
            {
                throw new RegistryException("The registry pointed to a different origin. Refusing to send the owner session there.");
            }
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }

        public Uri Location(HttpResponseMessage response)
        {
            var header = response.Headers.Location
                ?? throw new RegistryException("The registry did not return an upload location.");
            var resolved = header.IsAbsoluteUri ? header : new Uri(response.RequestMessage!.RequestUri!, header);
            if (!SameOrigin(resolved) || resolved.Fragment.Length != 0 || resolved.UserInfo.Length != 0)
            {
                throw new RegistryException("The registry returned an upload location on a different origin. Refusing to send the owner session there.");
            }
            return resolved;
        }

        private bool SameOrigin(Uri uri) =>
            uri.IsAbsoluteUri
            && string.Equals(uri.Scheme, Endpoint.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.IdnHost, Endpoint.IdnHost, StringComparison.OrdinalIgnoreCase)
            && uri.Port == Endpoint.Port;
    }

    private sealed record Blob(string Digest, long Size, string Path);

    private sealed record Image(byte[] Manifest, string ManifestDigest, string ManifestMediaType, IReadOnlyList<Blob> Blobs);

    private static class ImageLayout
    {
        public static async Task<Image> ReadAsync(string directory, CancellationToken ct)
        {
            var root = new DirectoryInfo(Path.GetFullPath(directory));
            if (!root.Exists || root.LinkTarget is not null)
            {
                throw new RegistryException($"{root.FullName} is not an OCI layout directory.");
            }
            var blobs = new DirectoryInfo(Path.Combine(root.FullName, "blobs", "sha256"));
            if (!blobs.Exists || blobs.LinkTarget is not null || blobs.Parent!.LinkTarget is not null)
            {
                throw new RegistryException($"{root.FullName} has no blobs/sha256 directory.");
            }

            using (var layout = JsonDocument.Parse(await ReadSmallAsync(Path.Combine(root.FullName, "oci-layout"), 4096, ct)))
            {
                if (layout.RootElement.ValueKind != JsonValueKind.Object
                    || !layout.RootElement.TryGetProperty("imageLayoutVersion", out var version)
                    || version.ValueKind != JsonValueKind.String || version.GetString() != "1.0.0")
                {
                    throw new RegistryException("oci-layout must declare imageLayoutVersion 1.0.0.");
                }
            }

            Descriptor target;
            using (var index = JsonDocument.Parse(await ReadSmallAsync(Path.Combine(root.FullName, "index.json"), MaxManifestBytes, ct)))
            {
                if (index.RootElement.ValueKind != JsonValueKind.Object
                    || !index.RootElement.TryGetProperty("manifests", out var manifests)
                    || manifests.ValueKind != JsonValueKind.Array)
                {
                    throw new RegistryException("index.json must list manifests.");
                }
                if (manifests.GetArrayLength() != 1)
                {
                    throw new RegistryException($"index.json lists {manifests.GetArrayLength()} manifests. Export one single-platform image.");
                }
                target = Describe(manifests[0], "index.json manifest");
            }
            if (target.MediaType is not (OciManifest or DockerManifest))
            {
                throw new RegistryException($"The image manifest type {target.MediaType} is not supported. Export one single-platform OCI or Docker v2 image.");
            }
            if (target.Size > MaxManifestBytes)
            {
                throw new RegistryException("The image manifest is too large.");
            }

            var manifest = await ReadVerifiedAsync(blobs, target, ct);
            var layers = new List<Descriptor>();
            using (var document = JsonDocument.Parse(manifest))
            {
                var element = document.RootElement;
                if (element.ValueKind != JsonValueKind.Object
                    || !element.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number || schema.GetInt32() != 2)
                {
                    throw new RegistryException("The image manifest must use schemaVersion 2.");
                }
                if (element.TryGetProperty("mediaType", out var declared)
                    && (declared.ValueKind != JsonValueKind.String || declared.GetString() != target.MediaType))
                {
                    throw new RegistryException("The image manifest media type does not match index.json.");
                }
                if (element.TryGetProperty("manifests", out _))
                {
                    throw new RegistryException("Multi-platform images are not supported. Export one single-platform image.");
                }
                if (!element.TryGetProperty("config", out var config))
                {
                    throw new RegistryException("The image manifest has no config.");
                }
                layers.Add(Describe(config, "config"));
                if (!element.TryGetProperty("layers", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
                {
                    throw new RegistryException("The image manifest has no layers.");
                }
                foreach (var layer in list.EnumerateArray())
                {
                    var descriptor = Describe(layer, "layer");
                    if (layer.TryGetProperty("urls", out _))
                    {
                        throw new RegistryException("Foreign layers with external URLs are not supported.");
                    }
                    layers.Add(descriptor);
                }
            }

            var result = new List<Blob>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var descriptor in layers)
            {
                if (!seen.Add(descriptor.Digest))
                {
                    continue;
                }
                var path = BlobPath(blobs, descriptor);
                result.Add(new Blob(descriptor.Digest, descriptor.Size, path));
            }
            return new Image(manifest, target.Digest, target.MediaType, result);
        }

        private static Descriptor Describe(JsonElement element, string what)
        {
            if (element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("mediaType", out var mediaType) || mediaType.ValueKind != JsonValueKind.String
                || !element.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String
                || !element.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number
                || !size.TryGetInt64(out var bytes) || bytes < 0)
            {
                throw new RegistryException($"The {what} descriptor needs mediaType, digest and size.");
            }
            var text = mediaType.GetString()!;
            if (text.Length is 0 or > 255 || text.Any(c => c <= ' ' || c > '~'))
            {
                throw new RegistryException($"The {what} descriptor has an invalid mediaType.");
            }
            if (!ValidDigest(digest.GetString()))
            {
                throw new RegistryException($"The {what} descriptor must use a sha256 digest with 64 lowercase hex digits.");
            }
            return new Descriptor(text, digest.GetString()!, bytes);
        }

        private static string BlobPath(DirectoryInfo blobs, Descriptor descriptor)
        {
            var path = Path.GetFullPath(Path.Combine(blobs.FullName, descriptor.Digest[7..]));
            if (!string.Equals(Path.GetDirectoryName(path), blobs.FullName, StringComparison.Ordinal))
            {
                throw new RegistryException($"Blob {descriptor.Digest} resolves outside the layout.");
            }
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget is not null)
            {
                throw new RegistryException($"Blob {descriptor.Digest} is missing from blobs/sha256 or is not a regular file.");
            }
            if (file.Length != descriptor.Size)
            {
                throw new RegistryException($"Blob {descriptor.Digest} has {file.Length} bytes, expected {descriptor.Size}.");
            }
            return path;
        }

        private static async Task<byte[]> ReadVerifiedAsync(DirectoryInfo blobs, Descriptor descriptor, CancellationToken ct)
        {
            var bytes = await File.ReadAllBytesAsync(BlobPath(blobs, descriptor), ct);
            if (bytes.LongLength != descriptor.Size || "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)) != descriptor.Digest)
            {
                throw new RegistryException($"Blob {descriptor.Digest} does not match its digest.");
            }
            return bytes;
        }

        private static async Task<byte[]> ReadSmallAsync(string path, int limit, CancellationToken ct)
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget is not null)
            {
                throw new RegistryException($"{path} is missing or is not a regular file.");
            }
            if (file.Length > limit)
            {
                throw new RegistryException($"{path} is too large.");
            }
            return await File.ReadAllBytesAsync(path, ct);
        }

        private sealed record Descriptor(string MediaType, string Digest, long Size);
    }

    private sealed class RegistryException(string message, string code = "registry_error") : Exception(message)
    {
        public string Code { get; } = code;
    }
}
