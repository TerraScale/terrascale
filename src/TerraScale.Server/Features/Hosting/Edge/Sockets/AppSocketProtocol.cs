using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Rooms;

namespace TerraScale.Server.Features.Hosting.Edge.Sockets;

internal static partial class AppSocketProtocol
{
    public const string BroadcastEventName = "message";
    public const int MaxCloseReasonBytes = 123;

    private static readonly SearchValues<char> TokenSeparators =
        SearchValues.Create("()<>@,;:\\\"/[]?={} \t");

    private static readonly SearchValues<char> AuthorityDisallowedChars =
        SearchValues.Create("/?#@");

    public static OriginCheckOutcome CheckOrigin(AppEdgeRequest request)
    {
        var headers = request.Http.Request.Headers;
        var origins = headers.Origin;
        if (origins.Count == 0)
        {
            var fetchSite = headers["Sec-Fetch-Site"].ToString();
            if (fetchSite.Length > 0 && !string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase))
            {
                return new OriginCheckRejected("Cross-site WebSocket requests must send an allowed Origin header.");
            }

            return new OriginCheckAllowed();
        }

        if (origins.Count > 1)
        {
            return new OriginCheckRejected("Multiple Origin headers are not allowed.");
        }

        var rawOrigin = origins[0];
        if (!TryNormalizeOrigin(rawOrigin, out var normalizedOrigin))
        {
            return new OriginCheckRejected("The WebSocket Origin header is invalid.");
        }

        if (TryBuildRequestOrigin(request, out var requestOrigin)
            && string.Equals(normalizedOrigin, requestOrigin, StringComparison.Ordinal))
        {
            return new OriginCheckAllowed();
        }

        var allowedOrigins = request.Manifest.SocketOrigins;
        for (var i = 0; i < allowedOrigins.Count; i++)
        {
            if (TryNormalizeOrigin(allowedOrigins[i], out var allowed)
                && string.Equals(normalizedOrigin, allowed, StringComparison.Ordinal))
            {
                return new OriginCheckAllowed();
            }
        }

        return new OriginCheckRejected("The WebSocket Origin is not allowed for this application.");
    }

    public static bool TryNormalizeOrigin(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(raw) || string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (var i = 0; i < raw.Length; i++)
        {
            if (char.IsControl(raw[i]) || char.IsWhiteSpace(raw[i]))
            {
                return false;
            }
        }

        var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
        {
            return false;
        }

        var authority = raw.AsSpan(schemeEnd + 3);
        if (authority.IsEmpty || authority.ContainsAny(AuthorityDisallowedChars))
        {
            return false;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("https" or "http"))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Port is <= 0 or > 65535)
        {
            return false;
        }

        var host = FormatOriginHost(uri);
        if (host.Length == 0)
        {
            return false;
        }

        var isDefaultPort = (scheme == "https" && uri.Port == 443) || (scheme == "http" && uri.Port == 80);
        normalized = isDefaultPort ? $"{scheme}://{host}" : $"{scheme}://{host}:{uri.Port}";
        return true;
    }

    public static SocketDirectiveOutcome ParseConnectDirective(
        AppCallOutput output,
        AppManifest manifest,
        AppTenant? tenant,
        IList<string> requestedProtocols,
        AppSocketOptions options)
    {
        if (output.Meta.ValueKind != JsonValueKind.Object)
        {
            return new SocketDirectiveInvalid("Connect output metadata must be an object.");
        }

        var status = 200;
        if (output.Meta.TryGetProperty("status", out var statusEl))
        {
            if (statusEl.ValueKind != JsonValueKind.Number || !statusEl.TryGetInt32(out status))
            {
                return new SocketDirectiveInvalid("Connect response status must be an integer.");
            }
        }

        if (!output.Meta.TryGetProperty("directive", out var directiveEl) || directiveEl.ValueKind == JsonValueKind.Null)
        {
            return new SocketDirectivePassThrough();
        }

        if (directiveEl.ValueKind != JsonValueKind.Object)
        {
            return new SocketDirectiveInvalid("Connect directive must be an object.");
        }

        if (!directiveEl.TryGetProperty("kind", out var kindEl) || kindEl.ValueKind != JsonValueKind.String)
        {
            return new SocketDirectiveInvalid("Connect directive must specify kind.");
        }

        var kind = kindEl.GetString();
        if (!string.Equals(kind, "socket", StringComparison.Ordinal))
        {
            return new SocketDirectiveInvalid("Only socket directives are allowed on WebSocket upgrades.");
        }

        if (status != 200)
        {
            return new SocketDirectivePassThrough();
        }

        List<string> rooms = [];
        if (directiveEl.TryGetProperty("room", out var roomEl) && roomEl.ValueKind != JsonValueKind.Null)
        {
            if (roomEl.ValueKind != JsonValueKind.Array)
            {
                return new SocketDirectiveInvalid("Socket directive room must be an array of room names.");
            }

            if (roomEl.GetArrayLength() > options.MaxRoomsPerConnection)
            {
                return new SocketDirectiveInvalid("Socket directive exceeds maximum rooms per connection.");
            }

            HashSet<string>? seen = null;
            foreach (var item in roomEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } roomName)
                {
                    return new SocketDirectiveInvalid("Socket directive contains an invalid room name.");
                }

                var scopedError = AppRoomScope.Resolve(manifest, tenant, roomName) switch
                {
                    ScopedRoom => (string?)null,
                    ScopedRoomRejected rejected => rejected.Message,
                };
                if (scopedError is not null)
                {
                    return new SocketDirectiveInvalid(scopedError);
                }

                seen ??= new HashSet<string>(StringComparer.Ordinal);
                if (seen.Add(roomName))
                {
                    rooms.Add(roomName);
                }
            }
        }

        byte[]? state = null;
        if (directiveEl.TryGetProperty("state", out var stateEl))
        {
            if (!TrySerializeState(stateEl, options.MaxStateBytes, out state))
            {
                return new SocketDirectiveInvalid("Connection state exceeds the 16 KiB limit.");
            }
        }

        string? subprotocol = null;
        if (directiveEl.TryGetProperty("subprotocol", out var subEl) && subEl.ValueKind != JsonValueKind.Null)
        {
            if (subEl.ValueKind != JsonValueKind.String || subEl.GetString() is not { } candidate || !IsValidSubprotocol(candidate))
            {
                return new SocketDirectiveInvalid("Socket directive subprotocol is invalid.");
            }

            var offered = false;
            for (var i = 0; i < requestedProtocols.Count; i++)
            {
                if (string.Equals(requestedProtocols[i], candidate, StringComparison.Ordinal))
                {
                    offered = true;
                    break;
                }
            }

            if (!offered)
            {
                return new SocketDirectiveInvalid("Socket directive selected a subprotocol not requested by the client.");
            }

            subprotocol = candidate;
        }

        return new SocketDirectiveAccepted(rooms, state, subprotocol);
    }

    public static RoomFrameOutcome FormatRoomMessage(AppRoomMessage message, int maxBytes)
    {
        if (message.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            if (message.Body.Length > maxBytes)
            {
                return new RoomFrameSkipped();
            }

            if (!message.Binary && !Utf8.IsValid(message.Body.Span))
            {
                return new RoomFrameSkipped();
            }

            return new FormattedRoomFrame(message.Body, message.Binary);
        }

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("event", message.Name);
            writer.WritePropertyName("data");
            message.Data.WriteTo(writer);
            writer.WriteEndObject();
        }

        if (buffer.WrittenCount > maxBytes)
        {
            return new RoomFrameSkipped();
        }

        return new FormattedRoomFrame(buffer.WrittenSpan.ToArray(), Binary: false);
    }

    public static int NormalizeWireCloseCode(int code)
    {
        if (code is 1000 or 1001 or 1002 or 1003 or 1007 or 1008 or 1009 or 1010 or 1011 or (>= 3000 and <= 4999))
        {
            return code;
        }

        return (int)WebSocketCloseStatus.NormalClosure;
    }

    public static string TruncateCloseReason(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (Encoding.UTF8.GetByteCount(text) <= MaxCloseReasonBytes)
        {
            return text;
        }

        var bytes = 0;
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > MaxCloseReasonBytes)
            {
                break;
            }

            bytes += runeBytes;
            length += rune.Utf16SequenceLength;
        }

        return text[..length];
    }

    private static bool TryBuildRequestOrigin(AppEdgeRequest request, out string normalized)
    {
        normalized = string.Empty;
        var scheme = request.Http.Request.Scheme;
        if (string.IsNullOrEmpty(scheme))
        {
            return false;
        }

        var lowerScheme = scheme.ToLowerInvariant();
        if (lowerScheme is not ("http" or "https"))
        {
            return false;
        }

        var hostValue = request.Http.Request.Host.HasValue
            ? request.Http.Request.Host.Value
            : request.Host;
        if (string.IsNullOrWhiteSpace(hostValue))
        {
            return false;
        }

        return TryNormalizeOrigin($"{lowerScheme}://{hostValue}", out normalized);
    }

    private static string FormatOriginHost(Uri uri)
    {
        if (uri.HostNameType == UriHostNameType.IPv6)
        {
            return IPAddress.TryParse(uri.Host, out var ip) ? $"[{ip}]" : uri.Host.ToLowerInvariant();
        }

        return uri.IdnHost.ToLowerInvariant();
    }

    private static bool IsValidSubprotocol(string value)
    {
        if (value.Length is 0 or > 128)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c <= 0x20 || c >= 0x7F)
            {
                return false;
            }
        }

        return value.AsSpan().IndexOfAny(TokenSeparators) < 0;
    }
}
