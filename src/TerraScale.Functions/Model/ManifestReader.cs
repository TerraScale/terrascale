using System.Text.Json;
using System.Text.RegularExpressions;

namespace TerraScale.Functions.Model;

public readonly union ManifestRead(FunctionManifest, ManifestInvalid);

public sealed record ManifestInvalid(string Message);

public static partial class ManifestReader
{
    public const int MaxHandlers = 64;

    public static ManifestRead Read(ReadOnlySpan<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            return Read(document.RootElement);
        }
        catch (JsonException error)
        {
            return new ManifestInvalid("the manifest is not valid JSON: " + error.Message);
        }
    }

    private static ManifestRead Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("handlers", out var handlers) || handlers.ValueKind != JsonValueKind.Array)
        {
            return new ManifestInvalid("the manifest needs a handlers array");
        }

        if (handlers.GetArrayLength() > MaxHandlers)
        {
            return new ManifestInvalid($"a function can have at most {MaxHandlers} handlers");
        }

        var list = new List<FunctionHandler>();
        foreach (var handler in handlers.EnumerateArray())
        {
            var name = Text(handler, "name");
            if (name is null || !HandlerName().IsMatch(name))
            {
                return new ManifestInvalid($"handler name {name ?? "(missing)"} must match ^[a-zA-Z][a-zA-Z0-9_]{{0,62}}$");
            }

            if (list.Any(existing => existing.Name == name))
            {
                return new ManifestInvalid($"handler {name} is declared twice");
            }

            switch (Trigger(handler))
            {
                case HandlerTrigger trigger:
                    list.Add(new FunctionHandler(name, trigger));
                    break;
                case ManifestInvalid invalid:
                    return new ManifestInvalid($"handler {name}: {invalid.Message}");
            }
        }

        return new FunctionManifest(
            list,
            Strings(root, "secrets"),
            Strings(root, "databases"),
            Strings(root, "buckets"),
            Strings(root, "queues"),
            Text(root, "sdkVersion") ?? "0");
    }

    private static TriggerRead Trigger(JsonElement handler)
    {
        var fields = new Fields(handler);
        var trigger = fields.Text("trigger");
        HandlerTrigger? read = trigger switch
        {
            "call" => new CallTrigger(fields.Access(HandlerAccess.ApiKey)),
            "http" => new HttpTrigger(fields.Required("path", static path => path.StartsWith('/') && path.Length <= 256), fields.Methods(), fields.Access(HandlerAccess.Public)),
            "schedule" => new ScheduleTrigger(
                fields.Required("cron", static cron => cron.Length is > 0 and <= 128),
                fields.Text("timezone") ?? "UTC",
                fields.Choice("overlap", ScheduleOverlap.Skip, ("skip", ScheduleOverlap.Skip), ("queue", ScheduleOverlap.Queue), ("allow", ScheduleOverlap.Allow)),
                fields.Choice("catchUp", ScheduleCatchUp.Latest, ("latest", ScheduleCatchUp.Latest), ("all", ScheduleCatchUp.All), ("none", ScheduleCatchUp.None))),
            "change" => new ChangeTrigger(
                fields.Required("database", static database => database.Length is > 0 and <= 128),
                fields.Text("collection"),
                fields.Ops(),
                fields.Number("batch", 100, 1, 1000),
                TimeSpan.FromMilliseconds(fields.Number("maxWaitMs", 200, 0, 1000)),
                fields.Number("concurrency", 1, 1, 16),
                fields.Choice("onFailure", ChangeFailureMode.Skip, ("skip", ChangeFailureMode.Skip), ("block", ChangeFailureMode.Block)),
                fields.Choice("consistency", ChangeConsistency.Available, ("available", ChangeConsistency.Available), ("strict", ChangeConsistency.Strict)),
                fields.Choice("mode", ChangeDeliveryMode.All, ("all", ChangeDeliveryMode.All), ("latest", ChangeDeliveryMode.Latest)),
                fields.Choice("onEpochChange", ChangeEpochMode.Resync, ("resync", ChangeEpochMode.Resync), ("block", ChangeEpochMode.Block)),
                fields.Flag("includeOwnWrites"),
                fields.Number("maxAttempts", 10, 1, 50)),
            "queue" => new QueueTrigger(
                fields.Required("queue", static queue => queue.Length is > 0 and <= 128),
                fields.Number("concurrency", 1, 1, 16),
                fields.Number("batchSize", 1, 1, 25)),
            "job" => new JobTrigger(),
            _ => null,
        };
        if (read is not { } value)
        {
            return new ManifestInvalid($"trigger {trigger ?? "(missing)"} is not known");
        }

        return fields.Problem is { } problem ? new ManifestInvalid(problem) : value;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static List<string> Strings(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.String).Select(static item => item.GetString()!).Distinct().Take(256)]
            : [];

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex HandlerName();

    private readonly union TriggerRead(HandlerTrigger, ManifestInvalid);

    private sealed class Fields(JsonElement element)
    {
        private static readonly string[] AllOps = ["insert", "update", "delete"];
        private static readonly string[] AllMethods = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];

        public string? Problem { get; private set; }

        public string? Text(string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                Fail($"{name} must be a string");
                return null;
            }

            return value.GetString();
        }

        public string Required(string name, Func<string, bool> valid)
        {
            var text = Text(name);
            if (text is null || !valid(text))
            {
                Fail(text is null ? $"{name} is required" : $"{name} {Quote(text)} is not valid");
                return string.Empty;
            }

            return text;
        }

        public T Choice<T>(string name, T absent, params (string Text, T Value)[] options)
        {
            var text = Text(name);
            if (text is null)
            {
                return absent;
            }

            foreach (var option in options)
            {
                if (string.Equals(option.Text, text, StringComparison.Ordinal))
                {
                    return option.Value;
                }
            }

            Fail($"{name} {Quote(text)} is not one of {string.Join(", ", options.Select(static option => option.Text))}");
            return absent;
        }

        public HandlerAccess Access(HandlerAccess absent) =>
            Choice("access", absent, ("public", HandlerAccess.Public), ("signed-in", HandlerAccess.SignedIn), ("api-key", HandlerAccess.ApiKey));

        public int Number(string name, int absent, int minimum, int maximum)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                return absent;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < minimum || number > maximum)
            {
                Fail($"{name} must be a whole number from {minimum} to {maximum}");
                return absent;
            }

            return number;
        }

        public bool Flag(string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                return false;
            }

            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                Fail($"{name} must be true or false");
                return false;
            }

            return value.GetBoolean();
        }

        public List<string> Ops() => List("ops", AllOps, AllOps);

        public List<string> Methods() => List("methods", ["GET"], AllMethods);

        private List<string> List(string name, IReadOnlyList<string> absent, string[] allowed)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                return [.. absent];
            }

            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is 0 or > 16)
            {
                Fail($"{name} must be a list of 1 to 16 of {string.Join(", ", allowed)}");
                return [.. absent];
            }

            var list = new List<string>();
            foreach (var item in value.EnumerateArray())
            {
                var text = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (text is null || !allowed.Contains(text, StringComparer.Ordinal))
                {
                    Fail($"{name} contains {Quote(text ?? item.GetRawText())}, which is not one of {string.Join(", ", allowed)}");
                    return [.. absent];
                }

                if (!list.Contains(text, StringComparer.Ordinal))
                {
                    list.Add(text);
                }
            }

            return list;
        }

        private void Fail(string problem) => Problem ??= problem;

        private static string Quote(string text) => "\"" + (text.Length > 64 ? text[..64] + "..." : text) + "\"";
    }
}
