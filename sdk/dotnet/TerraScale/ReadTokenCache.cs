using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;

namespace TerraScale;

internal sealed class EdgeReadTokenCache
{
    private const int RefreshMarginSeconds = 30;

    private const int MaxTokenLength = 4096;

    private const string FilesHost = "files.terrascale.tech";

    private readonly Lock _gate = new();

    private readonly Dictionary<string, CachedReadToken> _entries = new(StringComparer.Ordinal);

    private volatile bool _hasEntries;

    private string? _owner;

    internal readonly record struct CachedReadToken(string Token, string ProjectId, long ExpiresAt);

    public bool HasEntries => _hasEntries;

    public CachedReadToken? TryGet(string projectKey, string? owner, TimeProvider timeProvider)
    {
        if (!_hasEntries)
        {
            return null;
        }
        var minExpiry = timeProvider.GetUtcNow().ToUnixTimeSeconds() + RefreshMarginSeconds;
        lock (_gate)
        {
            if (!string.Equals(_owner, owner, StringComparison.Ordinal) || !_entries.TryGetValue(projectKey, out var entry))
            {
                return null;
            }
            if (entry.ExpiresAt > minExpiry)
            {
                return entry;
            }
            _entries.Remove(projectKey);
            _hasEntries = _entries.Count > 0;
            return null;
        }
    }

    public void Observe(string? raw, bool inferredProject, string? owner, TimeProvider timeProvider)
    {
        if (!TryParse(raw, out var projectId, out var expiresAt))
        {
            return;
        }
        var minExpiry = timeProvider.GetUtcNow().ToUnixTimeSeconds() + RefreshMarginSeconds;
        if (expiresAt <= minExpiry)
        {
            return;
        }
        var entry = new CachedReadToken(raw!, projectId, expiresAt);
        lock (_gate)
        {
            if (!string.Equals(_owner, owner, StringComparison.Ordinal))
            {
                _entries.Clear();
                _owner = owner;
            }
            PutLocked(projectId, entry);
            if (inferredProject)
            {
                PutLocked(string.Empty, entry);
            }
            _hasEntries = true;
        }
    }

    public void Evict(string projectKey, string token)
    {
        if (!_hasEntries)
        {
            return;
        }
        lock (_gate)
        {
            if (_entries.TryGetValue(projectKey, out var current) && string.Equals(current.Token, token, StringComparison.Ordinal))
            {
                _entries.Remove(projectKey);
            }
            if (projectKey.Length == 0)
            {
                List<string>? matches = null;
                foreach (var (key, entry) in _entries)
                {
                    if (string.Equals(entry.Token, token, StringComparison.Ordinal))
                    {
                        (matches ??= []).Add(key);
                    }
                }
                if (matches is not null)
                {
                    foreach (var key in matches)
                    {
                        _entries.Remove(key);
                    }
                }
                _hasEntries = _entries.Count > 0;
                return;
            }
            if (_entries.TryGetValue(string.Empty, out var inferred) && string.Equals(inferred.Token, token, StringComparison.Ordinal))
            {
                _entries.Remove(string.Empty);
            }
            _hasEntries = _entries.Count > 0;
        }
    }

    public void Clear()
    {
        if (!_hasEntries)
        {
            return;
        }
        lock (_gate)
        {
            _entries.Clear();
            _hasEntries = false;
        }
    }

    private void PutLocked(string key, CachedReadToken entry)
    {
        if (!_entries.TryGetValue(key, out var existing) || entry.ExpiresAt >= existing.ExpiresAt)
        {
            _entries[key] = entry;
        }
    }

    internal static bool TryParse(string? raw, out string projectId, out long expiresAt)
    {
        projectId = string.Empty;
        expiresAt = 0;
        if (raw is not { Length: > 0 and <= MaxTokenLength })
        {
            return false;
        }
        var text = raw.AsSpan();
        if (text.ContainsAny('\r', '\n'))
        {
            return false;
        }
        var firstDot = text.IndexOf('.');
        if (firstDot <= 0)
        {
            return false;
        }
        var rest = text[(firstDot + 1)..];
        var secondRelative = rest.IndexOf('.');
        if (secondRelative <= 0 || secondRelative == rest.Length - 1 || rest[(secondRelative + 1)..].IndexOf('.') >= 0)
        {
            return false;
        }
        if (!text[..firstDot].SequenceEqual("v0"))
        {
            return false;
        }
        var encodedPayload = rest[..secondRelative];
        if (!Base64Url.IsValid(encodedPayload, out var payloadByteLength) || payloadByteLength <= 0)
        {
            return false;
        }
        if (payloadByteLength <= 512)
        {
            Span<byte> buffer = stackalloc byte[payloadByteLength];
            return Base64Url.TryDecodeFromChars(encodedPayload, buffer, out var written)
                && TryReadClaims(buffer[..written], out projectId, out expiresAt);
        }
        var rented = ArrayPool<byte>.Shared.Rent(payloadByteLength);
        try
        {
            return Base64Url.TryDecodeFromChars(encodedPayload, rented, out var written)
                && TryReadClaims(rented.AsSpan(0, written), out projectId, out expiresAt);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryReadClaims(ReadOnlySpan<byte> payload, out string projectId, out long expiresAt)
    {
        projectId = string.Empty;
        expiresAt = 0;
        try
        {
            var reader = new Utf8JsonReader(payload);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }
            string? parsedProject = null;
            string? parsedScope = null;
            long parsedExp = 0;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return false;
                }
                if (reader.ValueTextEquals("p"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                    {
                        return false;
                    }
                    parsedProject = reader.GetString();
                }
                else if (reader.ValueTextEquals("s"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                    {
                        return false;
                    }
                    parsedScope = reader.GetString();
                }
                else if (reader.ValueTextEquals("exp"u8))
                {
                    if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out parsedExp))
                    {
                        return false;
                    }
                }
                else
                {
                    if (!reader.Read())
                    {
                        return false;
                    }
                    reader.Skip();
                }
            }
            if (parsedProject is not { Length: > 0 } || !string.Equals(parsedScope, "read", StringComparison.Ordinal) || parsedExp <= 0)
            {
                return false;
            }
            projectId = parsedProject;
            expiresAt = parsedExp;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string? EligibleReadProjectKey(HttpMethod method, string path)
    {
        if (method != HttpMethod.Get)
        {
            return null;
        }
        var route = path.AsSpan();
        var queryIndex = route.IndexOf('?');
        if (queryIndex >= 0)
        {
            route = route[..queryIndex];
        }
        route = route.TrimStart('/');
        var offset = 0;
        if (!TryNextSegment(route, ref offset, out var first))
        {
            return null;
        }
        var projectStart = 0;
        var projectLength = 0;
        var hasProject = false;
        if (first.SequenceEqual("projects"))
        {
            var segmentStart = offset;
            if (!TryNextSegment(route, ref offset, out var projectSegment) || !TryNextSegment(route, ref offset, out first))
            {
                return null;
            }
            projectStart = segmentStart;
            projectLength = projectSegment.Length;
            hasProject = true;
        }
        if (!first.SequenceEqual("databases")
            || !TryNextSegment(route, ref offset, out var database)
            || database.StartsWith("tsdb_", StringComparison.Ordinal)
            || !TryNextSegment(route, ref offset, out var collections)
            || !collections.SequenceEqual("collections")
            || !TryNextSegment(route, ref offset, out _)
            || !TryNextSegment(route, ref offset, out var resource))
        {
            return null;
        }
        var eligible = resource switch
        {
            "count" or "search" => offset == route.Length,
            "documents" => offset == route.Length || (TryNextSegment(route, ref offset, out _) && offset == route.Length),
            _ => false,
        };
        if (!eligible)
        {
            return null;
        }
        if (!hasProject)
        {
            return string.Empty;
        }
        var projectSpan = route.Slice(projectStart, projectLength);
        var rawProject = projectSpan.ToString();
        return projectSpan.Contains('%') ? Uri.UnescapeDataString(rawProject) : rawProject;
    }

    public static bool IsInferredProjectPath(string path) =>
        path.AsSpan().TrimStart('/').StartsWith("databases/", StringComparison.Ordinal);

    public static Uri ResolveFilesBaseAddress(Uri baseAddress, Uri? filesBaseUrl)
    {
        if (filesBaseUrl is not null)
        {
            if (!filesBaseUrl.IsAbsoluteUri)
            {
                throw new ArgumentException("FilesBaseUrl must be an absolute URI.", nameof(filesBaseUrl));
            }
            var text = filesBaseUrl.GetLeftPart(UriPartial.Path);
            return new Uri(text.EndsWith('/') ? text : $"{text}/", UriKind.Absolute);
        }
        if (string.Equals(baseAddress.Host, "terrascale.tech", StringComparison.OrdinalIgnoreCase)
            || string.Equals(baseAddress.Host, "www.terrascale.tech", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(baseAddress)
            {
                Host = FilesHost,
                Port = baseAddress.IsDefaultPort ? -1 : baseAddress.Port,
            };
            return builder.Uri;
        }
        return baseAddress;
    }

    private static bool TryNextSegment(ReadOnlySpan<char> route, ref int offset, out ReadOnlySpan<char> segment)
    {
        if (offset >= route.Length)
        {
            segment = default;
            return false;
        }
        var remaining = route[offset..];
        var slash = remaining.IndexOf('/');
        if (slash < 0)
        {
            segment = remaining;
            offset = route.Length;
            return !segment.IsEmpty;
        }
        segment = remaining[..slash];
        offset += slash + 1;
        return !segment.IsEmpty;
    }
}
