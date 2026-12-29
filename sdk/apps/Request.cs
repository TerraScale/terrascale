using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace TerraScale.Apps;

public sealed class Payment
{
    internal Payment(JsonElement value)
    {
        Reference = value.GetProperty("reference").GetString() ?? "";
        Receipt = value.GetProperty("receipt").GetString() ?? "";
        Amount = value.GetProperty("amount").GetInt32();
        Currency = value.GetProperty("currency").GetString() ?? "";
        Mode = value.GetProperty("mode").GetString() ?? "";
    }

    public string Reference { get; }
    public string Receipt { get; }
    public int Amount { get; }
    public string Currency { get; }
    public string Mode { get; }
}

public sealed class QueueDelivery
{
    internal QueueDelivery(JsonElement value)
    {
        Queue = value.GetProperty("queue").GetString() ?? "";
        Id = value.GetProperty("id").GetString() ?? "";
        Body = value.GetProperty("body").GetRawText();
        Group = value.TryGetProperty("group", out var group) ? group.GetString() : null;
        Attempt = value.GetProperty("attempt").GetInt32();
        EnqueuedAt = value.GetProperty("enqueuedAt").GetString() ?? "";
    }

    public string Queue { get; }
    public string Id { get; }
    public string Body { get; }
    public string? Group { get; }
    public int Attempt { get; }
    public string EnqueuedAt { get; }
}

public sealed class Request
{
    private readonly Dictionary<string, string> _fields;
    private readonly Dictionary<string, string> _state;
    private readonly Dictionary<string, string> _shared;
    private Dictionary<string, string>? _original;
    private readonly Dictionary<string, StateTable> _collections = new(StringComparer.Ordinal);

    internal Request(JsonElement root)
    {
        Method = root.GetProperty("method").GetString() ?? "";
        Host = root.TryGetProperty("host", out var host) ? host.GetString() ?? "" : "";
        PathBase = root.TryGetProperty("pathBase", out var pathBase) ? pathBase.GetString() ?? "" : "";
        Path = root.GetProperty("path").GetString() ?? "";
        Action = root.GetProperty("action").GetString() ?? "";
        UserId = root.GetProperty("userId").GetString() ?? "";
        UnixTime = root.TryGetProperty("unixTime", out var unixTime) ? unixTime.GetInt64() : 0;
        UnixTimeMs = root.TryGetProperty("unixTimeMs", out var unixTimeMs) && unixTimeMs.ValueKind == JsonValueKind.Number
            ? unixTimeMs.GetInt64()
            : UnixTime is > 0 and <= Queues.MaxTimestampMs / 1000 ? UnixTime * 1000 : 0;
        IsAdmin = root.TryGetProperty("isAdmin", out var isAdmin) && isAdmin.GetBoolean();
        InvocationId = root.TryGetProperty("invocationId", out var invocationId) ? invocationId.GetString() ?? "" : "";
        PaymentMode = root.TryGetProperty("paymentMode", out var mode) ? mode.GetString() ?? "" : "";
        Payment = root.TryGetProperty("payment", out var payment) && payment.ValueKind == JsonValueKind.Object
            ? new Payment(payment) : null;
        Body = root.GetProperty("body").GetString() ?? "";
        Message = root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            ? new QueueDelivery(message) : null;
        HasDatabase = root.TryGetProperty("hasDatabase", out var attached) && attached.GetBoolean();
        Documents = root.TryGetProperty("documents", out var data) && data.ValueKind == JsonValueKind.Object
            ? new Documents(data) : null;
        if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
        {
            var sets = new List<Documents>();
            foreach (var item in results.EnumerateArray())
            {
                sets.Add(new Documents(item));
            }
            Results = sets;
            Documents ??= sets.Count > 0 ? sets[0] : null;
        }
        else
        {
            Results = Documents is null ? null : [Documents];
        }
        if (root.TryGetProperty("uploads", out var uploads) && uploads.ValueKind == JsonValueKind.Object)
        {
            var items = new List<Upload>();
            foreach (var item in uploads.GetProperty("items").EnumerateArray())
            {
                items.Add(new Upload(item));
            }
            Uploads = items;
        }
        _fields = ReadValues(root.GetProperty("fields"));
        _state = ReadValues(root.GetProperty("state"));
        Partition = root.TryGetProperty("partition", out var partition) ? partition.GetString() ?? "" : "";
        _shared = root.TryGetProperty("shared", out var shared) && shared.ValueKind == JsonValueKind.Object
            ? ReadValues(shared) : _state;
    }

    public string Method { get; }
    public string Host { get; }
    public string PathBase { get; }
    public string Path { get; }
    public string Action { get; }
    public string UserId { get; }
    public long UnixTime { get; }
    public long UnixTimeMs { get; }
    public bool IsAdmin { get; }
    public string InvocationId { get; }
    public string Body { get; }
    public string PaymentMode { get; }
    public Payment? Payment { get; }
    public QueueDelivery? Message { get; }
    public string Partition { get; }
    public bool HasDatabase { get; }
    public IReadOnlyList<Upload>? Uploads { get; }
    public Documents? Documents { get; }
    public IReadOnlyList<Documents>? Results { get; }
    public IEnumerable<string> Keys => _state.Keys;
    public IEnumerable<string> SharedKeys => _shared.Keys;

    public string Shared(string key, string fallback = "") =>
        _shared.TryGetValue(key, out var value) ? value : fallback;

    public StateTable Collection(string name, string partition = "")
    {
        var key = $"db:{partition.Length}:{partition}:{name}";
        if (!_collections.TryGetValue(key, out var collection))
        {
            collection = new StateTable(Get(key));
            _collections.Add(key, collection);
        }
        return collection;
    }

    public string Field(string name, string fallback = "") =>
        _fields.TryGetValue(name, out var value) ? value : fallback;

    public string Get(string key, string fallback = "") =>
        _state.TryGetValue(key, out var value) ? value : fallback;

    public int Number(string key, int fallback = 0) =>
        int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    public void Set(string key, string value)
    {
        if (_state.TryGetValue(key, out var current) && current == value)
        {
            return;
        }

        _original ??= new(_state, StringComparer.Ordinal);
        _state[key] = value;
    }

    public void Set(string key, int value) => Set(key, value.ToString(CultureInfo.InvariantCulture));

    public void Remove(string key)
    {
        if (_state.ContainsKey(key))
        {
            _original ??= new(_state, StringComparer.Ordinal);
            _state.Remove(key);
        }
    }

    internal void WriteState(Utf8JsonWriter writer)
    {
        foreach (var (key, collection) in _collections)
        {
            collection.Save(this, key);
        }
        if (Method != "POST" || !HasChanges())
        {
            return;
        }

        writer.WriteStartObject("state");
        foreach (var (key, value) in _state)
        {
            writer.WriteString(key, value);
        }
        writer.WriteEndObject();
    }

    private bool HasChanges()
    {
        if (_original is null)
        {
            return false;
        }

        if (_original.Count != _state.Count)
        {
            return true;
        }

        foreach (var (key, value) in _original)
        {
            if (!_state.TryGetValue(key, out var current) || current != value)
            {
                return true;
            }
        }
        return false;
    }

    private static Dictionary<string, string> ReadValues(JsonElement element)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            values[property.Name] = property.Value.GetString() ?? "";
        }
        return values;
    }
}
