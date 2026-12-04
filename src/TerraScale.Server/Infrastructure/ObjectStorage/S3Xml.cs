using System.Globalization;
using System.Xml;

namespace TerraScale.Server.Infrastructure.ObjectStorage;

public sealed record S3ListPage(List<S3ObjectSummary> Objects, bool IsTruncated, string? NextContinuationToken);

public readonly record struct S3ErrorBody(string Code, string Message);

public static class S3Xml
{
    private const long MaxDocumentCharacters = 64L * 1024 * 1024;

    public static XmlReaderSettings CreateSettings() => new()
    {
        Async = true,
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreWhitespace = true,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        MaxCharactersInDocument = MaxDocumentCharacters,
        CloseInput = false,
    };

    public static async ValueTask<S3ListPage> ReadListPageAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = XmlReader.Create(stream, CreateSettings());
        var objects = new List<S3ObjectSummary>();
        var truncated = false;
        string? nextToken = null;
        await reader.MoveToContentAsync();
        while (!reader.EOF)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1)
            {
                switch (reader.LocalName)
                {
                    case "Contents":
                        objects.Add(await ReadContentsAsync(reader));
                        continue;
                    case "IsTruncated":
                        truncated = string.Equals(await reader.ReadElementContentAsStringAsync(), "true", StringComparison.OrdinalIgnoreCase);
                        continue;
                    case "NextContinuationToken":
                        nextToken = await reader.ReadElementContentAsStringAsync();
                        continue;
                    default:
                        await reader.SkipAsync();
                        continue;
                }
            }

            await reader.ReadAsync();
        }

        return new S3ListPage(objects, truncated, string.IsNullOrEmpty(nextToken) ? null : nextToken);
    }

    public static S3ErrorBody? ReadError(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(body.ToArray(), writable: false);
            var settings = CreateSettings();
            settings.Async = false;
            using var reader = XmlReader.Create(stream, settings);
            var code = string.Empty;
            var message = string.Empty;
            reader.MoveToContent();
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1)
                {
                    switch (reader.LocalName)
                    {
                        case "Code":
                            code = reader.ReadElementContentAsString();
                            continue;
                        case "Message":
                            message = reader.ReadElementContentAsString();
                            continue;
                        default:
                            reader.Skip();
                            continue;
                    }
                }

                reader.Read();
            }

            return code.Length == 0 && message.Length == 0 ? null : new S3ErrorBody(code, message);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static async ValueTask<S3ObjectSummary> ReadContentsAsync(XmlReader reader)
    {
        var key = string.Empty;
        var etag = string.Empty;
        long size = 0;
        DateTimeOffset? lastModified = null;
        if (reader.IsEmptyElement)
        {
            await reader.ReadAsync();
            return new S3ObjectSummary(key, size, etag, lastModified);
        }

        var depth = reader.Depth;
        await reader.ReadAsync();
        while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "Key":
                        key = await reader.ReadElementContentAsStringAsync();
                        continue;
                    case "ETag":
                        etag = await reader.ReadElementContentAsStringAsync();
                        continue;
                    case "Size":
                        size = long.TryParse(await reader.ReadElementContentAsStringAsync(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSize)
                            ? parsedSize
                            : 0;
                        continue;
                    case "LastModified":
                        lastModified = DateTimeOffset.TryParse(
                            await reader.ReadElementContentAsStringAsync(),
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                            out var parsedDate)
                            ? parsedDate
                            : null;
                        continue;
                    default:
                        await reader.SkipAsync();
                        continue;
                }
            }

            await reader.ReadAsync();
        }

        await reader.ReadAsync();
        return new S3ObjectSummary(key, size, etag, lastModified);
    }
}
