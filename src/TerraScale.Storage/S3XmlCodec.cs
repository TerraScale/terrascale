using System.Globalization;
using System.Security;
using System.Text;
using System.Xml;

namespace TerraScale.Storage;

internal readonly record struct S3ErrorBody(string Code, string Message);

internal static class S3XmlCodec
{
    public const int MaxListBodyBytes = 16 * 1024 * 1024;

    private const long MaxDocumentCharacters = 64L * 1024 * 1024;

    public static ReadOnlySpan<byte> TrimLeadingAsciiWhitespace(ReadOnlySpan<byte> body)
    {
        while (true)
        {
            if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
            {
                body = body[3..];
                continue;
            }

            if (body.Length > 0 && body[0] is 0x20 or 0x09 or 0x0D or 0x0A)
            {
                body = body[1..];
                continue;
            }

            return body;
        }
    }

    public static XmlReaderSettings CreateSettings(bool async = true) => new()
    {
        Async = async,
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreWhitespace = true,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        MaxCharactersInDocument = MaxDocumentCharacters,
        CloseInput = false,
    };

    public static async ValueTask<ObjectListPage> ReadListPageAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var body = await StorageStreams.ReadBoundedAsync(stream, MaxListBodyBytes, cancellationToken).ConfigureAwait(false);
        if (body is null)
        {
            throw new XmlException("S3 XML response exceeded size limit.");
        }

        var trimmed = TrimLeadingAsciiWhitespace(body);
        var offset = body.Length - trimmed.Length;
        await using var memoryStream = new MemoryStream(body, offset, trimmed.Length, writable: false);
        using var reader = XmlReader.Create(memoryStream, CreateSettings(async: true));
        var objects = new List<ObjectSummary>();
        var commonPrefixes = new List<string>();
        var truncated = false;
        string? nextToken = null;
        await reader.MoveToContentAsync().ConfigureAwait(false);
        while (!reader.EOF)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1)
            {
                switch (reader.LocalName)
                {
                    case "Contents":
                        objects.Add(await ReadContentsAsync(reader, cancellationToken).ConfigureAwait(false));
                        continue;
                    case "CommonPrefixes":
                        var prefix = await ReadCommonPrefixAsync(reader, cancellationToken).ConfigureAwait(false);
                        if (prefix.Length > 0)
                        {
                            commonPrefixes.Add(prefix);
                        }

                        continue;
                    case "IsTruncated":
                        truncated = string.Equals(
                            await reader.ReadElementContentAsStringAsync().ConfigureAwait(false),
                            "true",
                            StringComparison.OrdinalIgnoreCase);
                        continue;
                    case "NextContinuationToken":
                        nextToken = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                        continue;
                    default:
                        await reader.SkipAsync().ConfigureAwait(false);
                        continue;
                }
            }

            await reader.ReadAsync().ConfigureAwait(false);
        }

        return new ObjectListPage(objects, commonPrefixes, truncated, string.IsNullOrEmpty(nextToken) ? null : nextToken);
    }

    public static async ValueTask<BatchDeleteResult> ReadDeleteResultAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var body = await StorageStreams.ReadBoundedAsync(stream, MaxListBodyBytes, cancellationToken).ConfigureAwait(false);
        if (body is null)
        {
            throw new XmlException("S3 XML response exceeded size limit.");
        }

        var trimmed = TrimLeadingAsciiWhitespace(body);
        var offset = body.Length - trimmed.Length;
        await using var memoryStream = new MemoryStream(body, offset, trimmed.Length, writable: false);
        using var reader = XmlReader.Create(memoryStream, CreateSettings(async: true));
        var deletedCount = 0;
        var failures = new List<BatchDeleteFailure>();
        await reader.MoveToContentAsync().ConfigureAwait(false);
        while (!reader.EOF)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1)
            {
                switch (reader.LocalName)
                {
                    case "Deleted":
                        deletedCount++;
                        await reader.SkipAsync().ConfigureAwait(false);
                        continue;
                    case "Error":
                        failures.Add(await ReadDeleteErrorAsync(reader, cancellationToken).ConfigureAwait(false));
                        continue;
                    default:
                        await reader.SkipAsync().ConfigureAwait(false);
                        continue;
                }
            }

            await reader.ReadAsync().ConfigureAwait(false);
        }

        return new BatchDeleteResult(deletedCount, failures);
    }

    public static string? ReadTopLevelValue(ReadOnlySpan<byte> body, string localName)
    {
        body = TrimLeadingAsciiWhitespace(body);
        if (body.IsEmpty)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(body.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, CreateSettings(async: false));
            reader.MoveToContent();
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1)
                {
                    if (string.Equals(reader.LocalName, localName, StringComparison.Ordinal))
                    {
                        return reader.ReadElementContentAsString();
                    }

                    reader.Skip();
                    continue;
                }

                reader.Read();
            }

            return null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    public static string? ReadRootName(ReadOnlySpan<byte> body)
    {
        body = TrimLeadingAsciiWhitespace(body);
        if (body.IsEmpty)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(body.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, CreateSettings(async: false));
            return reader.MoveToContent() == XmlNodeType.Element ? reader.LocalName : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    public static S3ErrorBody? ReadError(ReadOnlySpan<byte> body)
    {
        body = TrimLeadingAsciiWhitespace(body);
        if (body.IsEmpty)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(body.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, CreateSettings(async: false));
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

    public static string BuildCompleteMultipartUpload(IReadOnlyList<(int PartNumber, string ETag, string? Crc32CBase64)> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var builder = new StringBuilder(64 + (parts.Count * 128));
        builder.Append("<CompleteMultipartUpload xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">");
        foreach (var (partNumber, etag, crc32CBase64) in parts)
        {
            builder.Append("<Part><PartNumber>")
                .Append(partNumber.ToString(CultureInfo.InvariantCulture))
                .Append("</PartNumber><ETag>")
                .Append(SecurityElement.Escape(etag))
                .Append("</ETag>");
            if (!string.IsNullOrEmpty(crc32CBase64))
            {
                builder.Append("<ChecksumCRC32C>")
                    .Append(SecurityElement.Escape(crc32CBase64))
                    .Append("</ChecksumCRC32C>");
            }

            builder.Append("</Part>");
        }

        builder.Append("</CompleteMultipartUpload>");
        return builder.ToString();
    }

    public static string BuildDeleteObjects(IReadOnlyList<string> objectKeys)
    {
        ArgumentNullException.ThrowIfNull(objectKeys);
        var builder = new StringBuilder(96 + (objectKeys.Count * 64));
        builder.Append("<Delete xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Quiet>true</Quiet>");
        foreach (var key in objectKeys)
        {
            builder.Append("<Object><Key>")
                .Append(SecurityElement.Escape(key))
                .Append("</Key></Object>");
        }

        builder.Append("</Delete>");
        return builder.ToString();
    }

    private static async ValueTask<ObjectSummary> ReadContentsAsync(XmlReader reader, CancellationToken cancellationToken)
    {
        var key = string.Empty;
        var etag = string.Empty;
        long size = 0;
        DateTimeOffset? lastModified = null;
        if (reader.IsEmptyElement)
        {
            await reader.ReadAsync().ConfigureAwait(false);
            return new ObjectSummary(key, size, etag, lastModified);
        }

        var depth = reader.Depth;
        await reader.ReadAsync().ConfigureAwait(false);
        while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "Key":
                        key = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                        continue;
                    case "ETag":
                        etag = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                        continue;
                    case "Size":
                        size = long.TryParse(
                            await reader.ReadElementContentAsStringAsync().ConfigureAwait(false),
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out var parsedSize)
                            ? parsedSize
                            : 0;
                        continue;
                    case "LastModified":
                        lastModified = DateTimeOffset.TryParse(
                            await reader.ReadElementContentAsStringAsync().ConfigureAwait(false),
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                            out var parsedDate)
                            ? parsedDate
                            : null;
                        continue;
                    default:
                        await reader.SkipAsync().ConfigureAwait(false);
                        continue;
                }
            }

            await reader.ReadAsync().ConfigureAwait(false);
        }

        await reader.ReadAsync().ConfigureAwait(false);
        return new ObjectSummary(key, size, etag, lastModified);
    }

    private static async ValueTask<string> ReadCommonPrefixAsync(XmlReader reader, CancellationToken cancellationToken)
    {
        var prefix = string.Empty;
        if (reader.IsEmptyElement)
        {
            await reader.ReadAsync().ConfigureAwait(false);
            return prefix;
        }

        var depth = reader.Depth;
        await reader.ReadAsync().ConfigureAwait(false);
        while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element)
            {
                if (string.Equals(reader.LocalName, "Prefix", StringComparison.Ordinal))
                {
                    prefix = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                    continue;
                }

                await reader.SkipAsync().ConfigureAwait(false);
                continue;
            }

            await reader.ReadAsync().ConfigureAwait(false);
        }

        await reader.ReadAsync().ConfigureAwait(false);
        return prefix;
    }

    private static async ValueTask<BatchDeleteFailure> ReadDeleteErrorAsync(XmlReader reader, CancellationToken cancellationToken)
    {
        var key = string.Empty;
        var code = string.Empty;
        var message = string.Empty;
        if (reader.IsEmptyElement)
        {
            await reader.ReadAsync().ConfigureAwait(false);
            return new BatchDeleteFailure(key, code, message);
        }

        var depth = reader.Depth;
        await reader.ReadAsync().ConfigureAwait(false);
        while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "Key":
                        key = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                        continue;
                    case "Code":
                        code = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                        continue;
                    case "Message":
                        message = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                        continue;
                    default:
                        await reader.SkipAsync().ConfigureAwait(false);
                        continue;
                }
            }

            await reader.ReadAsync().ConfigureAwait(false);
        }

        await reader.ReadAsync().ConfigureAwait(false);
        return new BatchDeleteFailure(key, code, message);
    }
}
