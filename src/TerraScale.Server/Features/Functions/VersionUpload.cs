using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Server.Features.Functions;

public sealed record UploadForm(ReadOnlyMemory<byte> Manifest, UploadedPart? Sources, IReadOnlyList<UploadedPart> Parts, string? Message);

public sealed record UploadRefused(int Status, string Code, string Message);

public readonly union UploadReadOutcome(UploadForm, UploadRefused);

public static class VersionUpload
{
    public const string RoleHeader = "X-TerraScale-Role";
    public const long MaxBodyBytes = 64L * 1024 * 1024;
    public const int MaxManifestBytes = 256 * 1024;
    public const int MaxSourcesBytes = 10 * 1024 * 1024;
    public const int MaxMessageBytes = 1024;
    public const int MaxParts = FrameLimits.MaxArtifactParts;

    private static readonly HashSet<string> Roles = new(StringComparer.Ordinal) { "module", "dependency", "linemap", "build_log", "other" };

    public static async ValueTask<UploadReadOutcome> ReadAsync(HttpRequest request, FunctionLanguage language, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ContentLength > MaxBodyBytes)
        {
            return TooLarge($"the upload is larger than {MaxBodyBytes / (1024 * 1024)} MiB");
        }

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType)
            || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
        {
            return new UploadRefused(StatusCodes.Status415UnsupportedMediaType, "invalid_artifact", "upload a version as multipart/form-data with a boundary");
        }

        var reader = new MultipartReader(boundary, request.Body) { HeadersLengthLimit = 16 * 1024, BodyLengthLimit = MaxBodyBytes };
        byte[]? manifest = null;
        UploadedPart? sources = null;
        string? message = null;
        var parts = new List<UploadedPart>();
        long total = 0;
        try
        {
            while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                    || HeaderUtilities.RemoveQuotes(disposition.Name).Value is not { Length: > 0 } name)
                {
                    return Malformed("every part needs a content-disposition with a name");
                }

                var limit = name switch
                {
                    "manifest" => MaxManifestBytes,
                    "sources" => MaxSourcesBytes,
                    "message" => MaxMessageBytes,
                    _ when name.StartsWith("build/", StringComparison.Ordinal) => FrameLimits.MaxCodeBytes(language) + FrameLimits.MaxLineMapBytes,
                    _ => -1,
                };
                if (limit < 0)
                {
                    return Malformed($"the part {name} is not part of the version format; use manifest, sources, message or build/<name>");
                }

                var bytes = await ReadLimitedAsync(section.Body, limit, cancellationToken);
                if (bytes is null)
                {
                    return TooLarge($"the part {name} is larger than {limit} bytes");
                }

                total += bytes.Length;
                if (total > MaxBodyBytes)
                {
                    return TooLarge($"the upload is larger than {MaxBodyBytes / (1024 * 1024)} MiB");
                }

                switch (name)
                {
                    case "manifest" when manifest is null:
                        manifest = bytes;
                        break;
                    case "sources" when sources is null:
                        sources = new UploadedPart("sources.tar.zst", "sources", "application/zstd", bytes);
                        break;
                    case "message" when message is null:
                        message = Encoding.UTF8.GetString(bytes).Trim();
                        break;
                    case "manifest" or "sources" or "message":
                        return Malformed($"the part {name} appears twice");
                    default:
                        var partName = name["build/".Length..];
                        var role = section.Headers?.TryGetValue(RoleHeader, out var roles) == true ? roles.ToString().Trim() : string.Empty;
                        if (!Roles.Contains(role))
                        {
                            return Malformed($"the part {name} needs the header {RoleHeader} with module, dependency, linemap, build_log or other");
                        }

                        if (partName.Length is 0 or > 200 || partName.Any(char.IsControl) || partName.Contains("..", StringComparison.Ordinal) || parts.Any(part => part.Name == partName))
                        {
                            return Malformed($"the part {name} needs a unique name of 1 to 200 printable characters");
                        }

                        if (parts.Count >= MaxParts)
                        {
                            return TooLarge($"a version has at most {MaxParts} build parts");
                        }

                        var mediaType = section.ContentType is { Length: > 0 and <= 128 } type ? type : "application/octet-stream";
                        parts.Add(new UploadedPart(partName, role, mediaType, bytes));
                        break;
                }
            }
        }
        catch (InvalidDataException error)
        {
            return Malformed("the multipart body is malformed: " + error.Message);
        }
        catch (IOException error)
        {
            return Malformed("the upload ended early: " + error.Message);
        }

        if (manifest is null)
        {
            return Malformed("the upload needs a manifest part");
        }

        if (parts.Count(static part => part.Role == "module") != 1)
        {
            return Malformed("the upload needs exactly one build part with role module");
        }

        var code = parts.Where(static part => part.Role is "module" or "dependency").Sum(static part => (long)part.Bytes.Length);
        if (code > FrameLimits.MaxCodeBytes(language))
        {
            return TooLarge($"the code parts are larger than {FrameLimits.MaxCodeBytes(language) / (1024 * 1024)} MiB");
        }

        return new UploadForm(manifest, sources, parts, message is { Length: > 0 } ? message : null);
    }

    private static async ValueTask<byte[]?> ReadLimitedAsync(Stream body, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static UploadRefused Malformed(string message) => new(StatusCodes.Status400BadRequest, "invalid_artifact", message);

    private static UploadRefused TooLarge(string message) => new(StatusCodes.Status413PayloadTooLarge, "invalid_artifact", message);
}
