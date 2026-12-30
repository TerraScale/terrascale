using System.Text.Json.Serialization.Metadata;
using System.Text.Json;

namespace TerraScale.Guest;

public sealed class LiveBuilder
{
    private readonly List<LiveWatch> watches = [];
    private string? room;
    private string renderExport;
    private Action<Utf8JsonWriter>? stateWriter;
    private string? shareKey;
    private Action<Utf8JsonWriter>? signalsWriter;
    private string? html;
    private string? selector;

    public LiveBuilder(string renderExport)
    {
        this.renderExport = renderExport;
    }

    public LiveBuilder Watch(string collection, string? database = null, Action<Utf8JsonWriter>? where = null)
    {
        watches.Add(new LiveWatch(database, collection, where));
        return this;
    }

    public LiveBuilder Room(string name)
    {
        room = name;
        return this;
    }

    public LiveBuilder Render(string exportName)
    {
        renderExport = exportName;
        return this;
    }

    public LiveBuilder State(Action<Utf8JsonWriter> writeState)
    {
        stateWriter = writeState;
        return this;
    }

    public LiveBuilder StateRaw(string json)
    {
        stateWriter = w => GuestJson.WriteRawJson(w, json);
        return this;
    }

    public LiveBuilder Share(string key)
    {
        shareKey = key;
        return this;
    }

    public LiveBuilder Signals<T>(T value, JsonTypeInfo<T> type) =>
        Signals(w => JsonSerializer.Serialize(w, value, type));

    public LiveBuilder Signals(Action<Utf8JsonWriter> writeSignals)
    {
        signalsWriter = writeSignals;
        return this;
    }

    public LiveBuilder SignalsRaw(string json)
    {
        signalsWriter = w => GuestJson.WriteRawJson(w, json);
        return this;
    }

    public LiveBuilder Html(string content, string? cssSelector = null)
    {
        html = content;
        selector = cssSelector;
        return this;
    }

    public AppResponse Build() => AppResponse.Live(this);

    internal void WriteDirective(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", "live");
        if (watches.Count > 0)
        {
            writer.WriteStartArray("watch");
            for (var i = 0; i < watches.Count; i++)
            {
                var item = watches[i];
                writer.WriteStartObject();
                if (item.Database is not null)
                {
                    writer.WriteString("database", item.Database);
                }

                writer.WriteString("collection", item.Collection);
                if (item.Where is not null)
                {
                    writer.WritePropertyName("where");
                    item.Where(writer);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (room is not null)
        {
            writer.WriteString("room", room);
        }

        writer.WriteString("render", renderExport);
        if (stateWriter is not null)
        {
            writer.WritePropertyName("state");
            stateWriter(writer);
        }

        if (shareKey is not null)
        {
            writer.WriteString("share", shareKey);
        }

        if (signalsWriter is not null)
        {
            writer.WritePropertyName("signals");
            signalsWriter(writer);
        }

        if (html is not null)
        {
            writer.WriteString("html", html);
        }

        if (selector is not null)
        {
            writer.WriteString("selector", selector);
        }

        writer.WriteEndObject();
    }

    private sealed record LiveWatch(string? Database, string Collection, Action<Utf8JsonWriter>? Where);
}

public sealed record LiveChangeItem(string Database, string Collection, string Id, string Op);
public sealed record LiveMessage(string Event, JsonElement Data);

public sealed record LiveRenderRequest(
    string Event,
    IReadOnlyList<LiveChangeItem> Changes,
    LiveMessage? Message,
    JsonElement State,
    RequestUser? User,
    RequestTenant? Tenant,
    string Path,
    string Query,
    string Version)
{
    internal static LiveRenderRequest FromMeta(JsonElement meta)
    {
        var changes = new List<LiveChangeItem>();
        if (meta.TryGetProperty("changes", out var changesEl) && changesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in changesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                changes.Add(new LiveChangeItem(
                    GuestJson.GetString(item, "database"),
                    GuestJson.GetString(item, "collection"),
                    GuestJson.GetString(item, "id"),
                    GuestJson.GetString(item, "op")));
            }
        }

        LiveMessage? message = null;
        if (meta.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.Object)
        {
            message = new LiveMessage(
                GuestJson.GetString(msgEl, "event"),
                GuestJson.GetElement(msgEl, "data"));
        }

        return new LiveRenderRequest(
            GuestJson.GetString(meta, "event"),
            changes,
            message,
            GuestJson.GetElement(meta, "state"),
            AppRequest.ParseUser(meta),
            AppRequest.ParseTenant(meta),
            GuestJson.GetString(meta, "path"),
            GuestJson.GetString(meta, "query"),
            GuestJson.GetString(meta, "version"));
    }
}

public sealed class LiveRenderResponse
{
    private readonly List<Action<Utf8JsonWriter>> events = [];
    private Action<Utf8JsonWriter>? stateWriter;

    public LiveRenderResponse Elements(string html, string? selector = null, string? mode = null)
    {
        events.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "elements");
            w.WriteString("html", html);
            if (selector is not null)
            {
                w.WriteString("selector", selector);
            }

            if (mode is not null)
            {
                w.WriteString("mode", mode);
            }

            w.WriteEndObject();
        });
        return this;
    }

    public LiveRenderResponse Signals<T>(T value, JsonTypeInfo<T> type) =>
        Signals(w => JsonSerializer.Serialize(w, value, type));

    public LiveRenderResponse Signals(Action<Utf8JsonWriter> writeSignals)
    {
        events.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "signals");
            w.WritePropertyName("signals");
            writeSignals(w);
            w.WriteEndObject();
        });
        return this;
    }

    public LiveRenderResponse Event(string name, Action<Utf8JsonWriter> writeData)
    {
        events.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "event");
            w.WriteString("name", name);
            w.WritePropertyName("data");
            writeData(w);
            w.WriteEndObject();
        });
        return this;
    }

    public LiveRenderResponse Redirect(string url)
    {
        events.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "redirect");
            w.WriteString("url", url);
            w.WriteEndObject();
        });
        return this;
    }

    public LiveRenderResponse Close()
    {
        events.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "close");
            w.WriteEndObject();
        });
        return this;
    }

    public LiveRenderResponse State(Action<Utf8JsonWriter> writeState)
    {
        stateWriter = writeState;
        return this;
    }

    internal byte[] EncodeFrame() =>
        AbiFrame.Encode(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("events");
            for (var i = 0; i < events.Count; i++)
            {
                events[i](w);
            }

            w.WriteEndArray();
            if (stateWriter is not null)
            {
                w.WritePropertyName("state");
                stateWriter(w);
            }

            w.WriteEndObject();
        });
}

public sealed class ProxyBuilder
{
    private readonly string url;
    private readonly List<HeaderPair> headers = [];
    private readonly List<HeaderPair> secretHeaders = [];
    private string? method;
    private string? transformExport;
    private int? idleTimeoutMs;

    public ProxyBuilder(string url)
    {
        this.url = url;
    }

    internal ReadOnlyMemory<byte> RequestBody { get; private set; } = ReadOnlyMemory<byte>.Empty;

    public ProxyBuilder Method(string httpMethod)
    {
        method = httpMethod;
        return this;
    }

    public ProxyBuilder Header(string name, string value)
    {
        headers.Add(new HeaderPair(name, value));
        return this;
    }

    public ProxyBuilder SecretHeader(string name, string template)
    {
        secretHeaders.Add(new HeaderPair(name, template));
        return this;
    }

    public ProxyBuilder Transform(string exportName)
    {
        transformExport = exportName;
        return this;
    }

    public ProxyBuilder IdleTimeoutMs(int milliseconds)
    {
        idleTimeoutMs = milliseconds;
        return this;
    }

    public ProxyBuilder Body(ReadOnlyMemory<byte> body)
    {
        RequestBody = body;
        return this;
    }

    public AppResponse Build() => AppResponse.Proxy(this);

    internal void WriteDirective(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", "proxy");
        writer.WriteString("url", url);
        if (method is not null)
        {
            writer.WriteString("method", method);
        }

        if (headers.Count > 0)
        {
            writer.WriteStartArray("headers");
            for (var i = 0; i < headers.Count; i++)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(headers[i].Name);
                writer.WriteStringValue(headers[i].Value);
                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        if (secretHeaders.Count > 0)
        {
            writer.WriteStartArray("secretHeaders");
            for (var i = 0; i < secretHeaders.Count; i++)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(secretHeaders[i].Name);
                writer.WriteStringValue(secretHeaders[i].Value);
                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        if (transformExport is not null)
        {
            writer.WriteString("transform", transformExport);
        }

        if (idleTimeoutMs is { } ms)
        {
            writer.WriteNumber("idleTimeoutMs", ms);
        }

        writer.WriteEndObject();
    }
}

public sealed record ProxyTransformRequest(string Event, string Data, long Index, JsonElement State)
{
    internal static ProxyTransformRequest FromMeta(JsonElement meta) =>
        new(
            GuestJson.GetString(meta, "event"),
            GuestJson.GetString(meta, "data"),
            GuestJson.GetInt64(meta, "index"),
            GuestJson.GetElement(meta, "state"));
}

public sealed class ProxyTransformResponse
{
    private readonly List<(string? Event, string Data)> events = [];
    private Action<Utf8JsonWriter>? stateWriter;
    private bool done;

    public ProxyTransformResponse Emit(string data, string? eventName = null)
    {
        events.Add((eventName, data));
        return this;
    }

    public ProxyTransformResponse State(Action<Utf8JsonWriter> writeState)
    {
        stateWriter = writeState;
        return this;
    }

    public ProxyTransformResponse Done()
    {
        done = true;
        return this;
    }

    internal byte[] EncodeFrame() =>
        AbiFrame.Encode(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("events");
            for (var i = 0; i < events.Count; i++)
            {
                var (ev, data) = events[i];
                w.WriteStartObject();
                if (ev is not null)
                {
                    w.WriteString("event", ev);
                }

                w.WriteString("data", data);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            if (stateWriter is not null)
            {
                w.WritePropertyName("state");
                stateWriter(w);
            }

            if (done)
            {
                w.WriteBoolean("done", true);
            }

            w.WriteEndObject();
        });
}

public sealed class SocketBuilder
{
    private readonly List<string> rooms = [];
    private Action<Utf8JsonWriter>? stateWriter;
    private string? subprotocol;

    public SocketBuilder Room(string name)
    {
        rooms.Add(name);
        return this;
    }

    public SocketBuilder Rooms(params string[] names)
    {
        rooms.AddRange(names);
        return this;
    }

    public SocketBuilder State(Action<Utf8JsonWriter> writeState)
    {
        stateWriter = writeState;
        return this;
    }

    public SocketBuilder Subprotocol(string protocol)
    {
        subprotocol = protocol;
        return this;
    }

    public AppResponse Build() => AppResponse.Socket(this);

    internal void WriteDirective(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", "socket");
        if (rooms.Count > 0)
        {
            writer.WriteStartArray("room");
            for (var i = 0; i < rooms.Count; i++)
            {
                writer.WriteStringValue(rooms[i]);
            }

            writer.WriteEndArray();
        }

        if (stateWriter is not null)
        {
            writer.WritePropertyName("state");
            stateWriter(writer);
        }

        if (subprotocol is not null)
        {
            writer.WriteString("subprotocol", subprotocol);
        }

        writer.WriteEndObject();
    }
}

public sealed record SocketMessageRequest(
    string Connection,
    IReadOnlyList<string> Rooms,
    JsonElement State,
    RequestUser? User,
    RequestTenant? Tenant,
    bool Binary,
    ReadOnlyMemory<byte> Body)
{
    public string Text => Body.IsEmpty ? "" : System.Text.Encoding.UTF8.GetString(Body.Span);

    internal static SocketMessageRequest FromMeta(JsonElement meta, ReadOnlyMemory<byte> body) =>
        new(
            GuestJson.GetString(meta, "connection"),
            ReadRooms(meta),
            GuestJson.GetElement(meta, "state"),
            AppRequest.ParseUser(meta),
            AppRequest.ParseTenant(meta),
            GuestJson.GetBool(meta, "binary"),
            body);

    internal static IReadOnlyList<string> ReadRooms(JsonElement meta)
    {
        var list = new List<string>();
        if (meta.TryGetProperty("rooms", out var el) && el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } r)
                {
                    list.Add(r);
                }
            }
        }

        return list;
    }
}

public sealed record SocketCloseRequest(string Connection, IReadOnlyList<string> Rooms, JsonElement State, int Code)
{
    internal static SocketCloseRequest FromMeta(JsonElement meta) =>
        new(
            GuestJson.GetString(meta, "connection"),
            SocketMessageRequest.ReadRooms(meta),
            GuestJson.GetElement(meta, "state"),
            GuestJson.GetInt32(meta, "code", 1000));
}

public sealed class SocketResponse
{
    private readonly List<Action<Utf8JsonWriter>> actions = [];
    private readonly List<byte[]> binaryParts = [];
    private Action<Utf8JsonWriter>? stateWriter;

    public SocketResponse Send(string text, string? connection = null)
    {
        actions.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "send");
            if (connection is not null)
            {
                w.WriteString("connection", connection);
            }

            w.WriteString("data", text);
            w.WriteEndObject();
        });
        return this;
    }

    public SocketResponse SendBinary(byte[] data, string? connection = null)
    {
        var partIndex = binaryParts.Count;
        binaryParts.Add(data);
        actions.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "send");
            if (connection is not null)
            {
                w.WriteString("connection", connection);
            }

            w.WriteNumber("dataIndex", partIndex);
            w.WriteEndObject();
        });
        return this;
    }

    public SocketResponse Broadcast(string room, string text, bool exceptSelf = false)
    {
        actions.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "broadcast");
            w.WriteString("room", room);
            if (exceptSelf)
            {
                w.WriteBoolean("exceptSelf", true);
            }

            w.WriteString("data", text);
            w.WriteEndObject();
        });
        return this;
    }

    public SocketResponse BroadcastBinary(string room, byte[] data, bool exceptSelf = false)
    {
        var partIndex = binaryParts.Count;
        binaryParts.Add(data);
        actions.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "broadcast");
            w.WriteString("room", room);
            if (exceptSelf)
            {
                w.WriteBoolean("exceptSelf", true);
            }

            w.WriteNumber("dataIndex", partIndex);
            w.WriteEndObject();
        });
        return this;
    }

    public SocketResponse Join(string room)
    {
        actions.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "join");
            w.WriteString("room", room);
            w.WriteEndObject();
        });
        return this;
    }

    public SocketResponse Leave(string room)
    {
        actions.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "leave");
            w.WriteString("room", room);
            w.WriteEndObject();
        });
        return this;
    }

    public SocketResponse Close(int? code = null, string? reason = null)
    {
        actions.Add(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "close");
            if (code is { } c)
            {
                w.WriteNumber("code", c);
            }

            if (reason is not null)
            {
                w.WriteString("reason", reason);
            }

            w.WriteEndObject();
        });
        return this;
    }

    public SocketResponse State(Action<Utf8JsonWriter> writeState)
    {
        stateWriter = writeState;
        return this;
    }

    internal byte[] EncodeFrame()
    {
        byte[] body;
        if (binaryParts.Count == 0)
        {
            body = [];
        }
        else
        {
            var total = 0;
            for (var i = 0; i < binaryParts.Count; i++)
            {
                total += binaryParts[i].Length;
            }

            body = new byte[total];
            var pos = 0;
            for (var i = 0; i < binaryParts.Count; i++)
            {
                binaryParts[i].CopyTo(body, pos);
                pos += binaryParts[i].Length;
            }
        }

        return AbiFrame.Encode(w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("actions");
            for (var i = 0; i < actions.Count; i++)
            {
                actions[i](w);
            }

            w.WriteEndArray();
            if (binaryParts.Count > 0)
            {
                w.WriteStartArray("parts");
                for (var i = 0; i < binaryParts.Count; i++)
                {
                    w.WriteNumberValue(binaryParts[i].Length);
                }

                w.WriteEndArray();
            }

            if (stateWriter is not null)
            {
                w.WritePropertyName("state");
                stateWriter(w);
            }

            w.WriteEndObject();
        }, body);
    }
}
