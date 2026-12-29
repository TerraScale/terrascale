using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Rooms;

namespace TerraScale.Server.Features.Hosting.Edge.Sockets;

internal static partial class AppSocketProtocol
{
    public static JsonElement BuildMessageMeta(
        string connectionId,
        IReadOnlyList<string> rooms,
        byte[]? state,
        AppCaller? user,
        AppTenant? tenant,
        bool binary)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("connection", connectionId);
            WriteRooms(writer, rooms);
            WriteState(writer, state);
            WriteUser(writer, user);
            WriteTenant(writer, tenant);
            writer.WriteBoolean("binary", binary);
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    public static JsonElement BuildCloseMeta(
        string connectionId,
        IReadOnlyList<string> rooms,
        byte[]? state,
        int code)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("connection", connectionId);
            WriteRooms(writer, rooms);
            WriteState(writer, state);
            writer.WriteNumber("code", code);
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    public static SocketActionsOutcome ParseActions(
        AppCallOutput output,
        AppManifest manifest,
        AppTenant? tenant,
        AppSocketOptions options)
    {
        if (output.Meta.ValueKind != JsonValueKind.Object)
        {
            return new SocketActionsInvalid("Socket handler output metadata must be an object.");
        }

        var hasState = false;
        byte[]? state = null;
        if (output.Meta.TryGetProperty("state", out var stateEl))
        {
            hasState = true;
            if (!TrySerializeState(stateEl, options.MaxStateBytes, out state))
            {
                return new SocketActionsInvalid("Connection state exceeds the 16 KiB limit.");
            }
        }

        ReadOnlyMemory<byte>[] parts = [];
        if (output.Meta.TryGetProperty("parts", out var partsEl) && partsEl.ValueKind != JsonValueKind.Null)
        {
            if (partsEl.ValueKind != JsonValueKind.Array)
            {
                return new SocketActionsInvalid("Socket handler parts must be an array of lengths.");
            }

            var partCount = partsEl.GetArrayLength();
            if (partCount > options.MaxActionsPerCall)
            {
                return new SocketActionsInvalid("Socket handler parts exceeds action limit.");
            }

            parts = new ReadOnlyMemory<byte>[partCount];
            long offset = 0;
            var index = 0;
            foreach (var lenEl in partsEl.EnumerateArray())
            {
                if (lenEl.ValueKind != JsonValueKind.Number || !lenEl.TryGetInt32(out var length) || length < 0)
                {
                    return new SocketActionsInvalid("Socket handler parts lengths must be non-negative integers.");
                }

                if (length > options.MaxMessageBytes)
                {
                    return new SocketActionsInvalid("Socket handler part exceeds the 64 KiB message limit.");
                }

                if (offset + length > output.Body.Length)
                {
                    return new SocketActionsInvalid("Socket handler parts exceed the response body length.");
                }

                parts[index++] = output.Body.Slice((int)offset, length);
                offset += length;
            }
        }

        List<SocketAction> actions = [];
        if (output.Meta.TryGetProperty("actions", out var actionsEl) && actionsEl.ValueKind != JsonValueKind.Null)
        {
            if (actionsEl.ValueKind != JsonValueKind.Array)
            {
                return new SocketActionsInvalid("Socket handler actions must be an array.");
            }

            if (actionsEl.GetArrayLength() > options.MaxActionsPerCall)
            {
                return new SocketActionsInvalid("Socket handler exceeded maximum actions per call.");
            }

            foreach (var actionEl in actionsEl.EnumerateArray())
            {
                if (actionEl.ValueKind != JsonValueKind.Object
                    || !actionEl.TryGetProperty("type", out var typeEl)
                    || typeEl.ValueKind != JsonValueKind.String
                    || typeEl.GetString() is not { } type)
                {
                    return new SocketActionsInvalid("Each socket action must be an object with a string type.");
                }

                var actionError = ParseSingleAction(type, actionEl, parts, manifest, tenant, options, actions);
                if (actionError is not null)
                {
                    return new SocketActionsInvalid(actionError);
                }
            }
        }

        return new SocketActionsParsed(actions, hasState, state);
    }

    private static string? ParseSingleAction(
        string type,
        JsonElement actionEl,
        ReadOnlyMemory<byte>[] parts,
        AppManifest manifest,
        AppTenant? tenant,
        AppSocketOptions options,
        List<SocketAction> actions)
    {
        switch (type)
        {
            case "send":
            {
                string? target = null;
                if (actionEl.TryGetProperty("connection", out var connEl) && connEl.ValueKind != JsonValueKind.Null)
                {
                    if (connEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(connEl.GetString()))
                    {
                        return "Send action connection must be a non-empty string.";
                    }

                    target = connEl.GetString();
                }

                if (!TryResolveActionPayload(actionEl, parts, options.MaxMessageBytes, out var payload, out var binary, out var payloadError))
                {
                    return payloadError;
                }

                actions.Add(new SocketSendAction(target, payload, binary));
                return null;
            }

            case "broadcast":
            {
                if (!TryReadScopedRoom(actionEl, manifest, tenant, out var room, out var roomError))
                {
                    return roomError;
                }

                var exceptSelf = false;
                if (actionEl.TryGetProperty("exceptSelf", out var exceptEl) && exceptEl.ValueKind != JsonValueKind.Null)
                {
                    if (exceptEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return "Broadcast exceptSelf must be a boolean.";
                    }

                    exceptSelf = exceptEl.GetBoolean();
                }

                if (!TryResolveActionPayload(actionEl, parts, options.MaxMessageBytes, out var payload, out var binary, out var payloadError))
                {
                    return payloadError;
                }

                actions.Add(new SocketBroadcastAction(room, exceptSelf, payload, binary));
                return null;
            }

            case "join":
            {
                if (!TryReadScopedRoom(actionEl, manifest, tenant, out var room, out var roomError))
                {
                    return roomError;
                }

                actions.Add(new SocketJoinAction(room));
                return null;
            }

            case "leave":
            {
                if (!TryReadScopedRoom(actionEl, manifest, tenant, out var room, out var roomError))
                {
                    return roomError;
                }

                actions.Add(new SocketLeaveAction(room));
                return null;
            }

            case "close":
            {
                var code = (int)WebSocketCloseStatus.NormalClosure;
                if (actionEl.TryGetProperty("code", out var codeEl) && codeEl.ValueKind != JsonValueKind.Null)
                {
                    if (codeEl.ValueKind != JsonValueKind.Number || !codeEl.TryGetInt32(out var parsedCode))
                    {
                        return "Close action code must be an integer.";
                    }

                    code = NormalizeWireCloseCode(parsedCode);
                }

                var reason = string.Empty;
                if (actionEl.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind != JsonValueKind.Null)
                {
                    if (reasonEl.ValueKind != JsonValueKind.String)
                    {
                        return "Close action reason must be a string.";
                    }

                    reason = TruncateCloseReason(reasonEl.GetString());
                }

                actions.Add(new SocketCloseAction(code, reason));
                return null;
            }

            default:
                return "Unknown socket action type.";
        }
    }

    private static bool TryReadScopedRoom(
        JsonElement actionEl,
        AppManifest manifest,
        AppTenant? tenant,
        out string room,
        out string error)
    {
        room = string.Empty;
        error = string.Empty;
        if (!actionEl.TryGetProperty("room", out var roomEl)
            || roomEl.ValueKind != JsonValueKind.String
            || roomEl.GetString() is not { } name)
        {
            error = "Room action requires a valid room name.";
            return false;
        }

        switch (AppRoomScope.Resolve(manifest, tenant, name))
        {
            case ScopedRoom:
                room = name;
                return true;
            case ScopedRoomRejected rejected:
                error = rejected.Message;
                return false;
        }

        return false;
    }

    private static bool TryResolveActionPayload(
        JsonElement actionEl,
        ReadOnlyMemory<byte>[] parts,
        int maxBytes,
        out ReadOnlyMemory<byte> payload,
        out bool binary,
        out string error)
    {
        payload = ReadOnlyMemory<byte>.Empty;
        binary = false;
        error = string.Empty;

        var hasData = actionEl.TryGetProperty("data", out var dataEl) && dataEl.ValueKind != JsonValueKind.Null;
        var hasIndex = actionEl.TryGetProperty("dataIndex", out var indexEl) && indexEl.ValueKind != JsonValueKind.Null;
        if (hasData == hasIndex)
        {
            error = "Send and broadcast actions must specify either data or dataIndex.";
            return false;
        }

        bool? explicitBinary = null;
        if (actionEl.TryGetProperty("binary", out var binaryEl) && binaryEl.ValueKind != JsonValueKind.Null)
        {
            if (binaryEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "Action binary flag must be a boolean.";
                return false;
            }

            explicitBinary = binaryEl.GetBoolean();
        }

        if (hasData)
        {
            if (dataEl.ValueKind != JsonValueKind.String || dataEl.GetString() is not { } text)
            {
                error = "Action data must be a string.";
                return false;
            }

            var byteCount = Encoding.UTF8.GetByteCount(text);
            if (byteCount > maxBytes)
            {
                error = "Action payload exceeds the 64 KiB message limit.";
                return false;
            }

            payload = byteCount == 0 ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes(text);
            binary = explicitBinary ?? false;
            return true;
        }

        if (indexEl.ValueKind != JsonValueKind.Number || !indexEl.TryGetInt32(out var partIndex) || partIndex < 0 || partIndex >= parts.Length)
        {
            error = "Action dataIndex is out of range of parts.";
            return false;
        }

        var slice = parts[partIndex];
        if (slice.Length > maxBytes)
        {
            error = "Action payload exceeds the 64 KiB message limit.";
            return false;
        }

        binary = explicitBinary ?? true;
        if (!binary && !Utf8.IsValid(slice.Span))
        {
            error = "Text action payload from parts must be valid UTF-8.";
            return false;
        }

        payload = slice;
        return true;
    }

    private static bool TrySerializeState(JsonElement element, int maxBytes, out byte[]? bytes)
    {
        bytes = null;
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return true;
        }

        var writer = new BoundedBufferWriter(maxBytes);
        using (var json = new Utf8JsonWriter(writer))
        {
            element.WriteTo(json);
        }

        if (writer.Exceeded)
        {
            return false;
        }

        bytes = writer.ToArray();
        return true;
    }

    private static void WriteRooms(Utf8JsonWriter writer, IReadOnlyList<string> rooms)
    {
        writer.WriteStartArray("rooms");
        for (var i = 0; i < rooms.Count; i++)
        {
            writer.WriteStringValue(rooms[i]);
        }

        writer.WriteEndArray();
    }

    private static void WriteState(Utf8JsonWriter writer, byte[]? state)
    {
        writer.WritePropertyName("state");
        if (state is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteRawValue(state, skipInputValidation: true);
        }
    }

    private static void WriteUser(Utf8JsonWriter writer, AppCaller? user)
    {
        writer.WritePropertyName("user");
        if (user is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("id", user.Id);
        if (user.Email is not null)
        {
            writer.WriteString("email", user.Email);
        }

        writer.WriteEndObject();
    }

    private static void WriteTenant(Utf8JsonWriter writer, AppTenant? tenant)
    {
        writer.WritePropertyName("tenant");
        if (tenant is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("id", tenant.Id);
        writer.WriteString("externalId", tenant.ExternalId);
        if (tenant.Slug is not null)
        {
            writer.WriteString("slug", tenant.Slug);
        }
        else
        {
            writer.WriteNull("slug");
        }

        writer.WriteEndObject();
    }

    private sealed class BoundedBufferWriter(int limit) : IBufferWriter<byte>
    {
        private byte[] _buffer = [];
        private int _written;

        public bool Exceeded { get; private set; }

        public void Advance(int count)
        {
            if (Exceeded)
            {
                return;
            }

            if (_written + count > limit)
            {
                Exceeded = true;
                return;
            }

            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (Exceeded)
            {
                var scratchSize = Math.Max(sizeHint, 256);
                if (_buffer.Length < scratchSize)
                {
                    _buffer = new byte[scratchSize];
                }

                return _buffer;
            }

            var needed = Math.Max(sizeHint, 64);
            var remaining = _buffer.Length - _written;
            if (remaining < needed)
            {
                var nextSize = Math.Max(_buffer.Length == 0 ? 128 : _buffer.Length * 2, _written + needed);
                var capped = Math.Min(nextSize, Math.Max(limit + 256, _written + needed));
                var next = new byte[capped];
                if (_written > 0)
                {
                    Buffer.BlockCopy(_buffer, 0, next, 0, _written);
                }

                _buffer = next;
            }

            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public byte[] ToArray()
        {
            if (_written == 0)
            {
                return [];
            }

            var result = new byte[_written];
            Buffer.BlockCopy(_buffer, 0, result, 0, _written);
            return result;
        }
    }
}
