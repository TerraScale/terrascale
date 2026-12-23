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
        var trigger = Text(handler, "trigger");
        var access = Text(handler, "access") switch
        {
            "public" => HandlerAccess.Public,
            "signed-in" => HandlerAccess.SignedIn,
            _ => HandlerAccess.ApiKey,
        };
        return trigger switch
        {
            "call" => (HandlerTrigger)new CallTrigger(access),
            "http" => Text(handler, "path") is { } path && path.StartsWith('/')
                ? (HandlerTrigger)new HttpTrigger(path, Strings(handler, "methods") is { Count: > 0 } methods ? methods : ["GET"], Text(handler, "access") is null ? HandlerAccess.Public : access)
                : new ManifestInvalid("an http handler needs a path starting with /"),
            "schedule" => Text(handler, "cron") is { Length: > 0 } cron
                ? (HandlerTrigger)new ScheduleTrigger(
                    cron,
                    Text(handler, "timezone") ?? "UTC",
                    Text(handler, "overlap") switch { "queue" => ScheduleOverlap.Queue, "allow" => ScheduleOverlap.Allow, _ => ScheduleOverlap.Skip },
                    Text(handler, "catchUp") switch { "all" => ScheduleCatchUp.All, "none" => ScheduleCatchUp.None, _ => ScheduleCatchUp.Latest })
                : new ManifestInvalid("a schedule handler needs a cron expression"),
            "change" => Text(handler, "database") is { Length: > 0 } database
                ? (HandlerTrigger)new ChangeTrigger(
                    database,
                    Text(handler, "collection"),
                    Strings(handler, "ops") is { Count: > 0 } ops ? ops : ["insert", "update", "delete"],
                    Math.Clamp(Number(handler, "batch") ?? 100, 1, 1000),
                    TimeSpan.FromMilliseconds(Math.Clamp(Number(handler, "maxWaitMs") ?? 200, 0, 1000)),
                    Math.Clamp(Number(handler, "concurrency") ?? 1, 1, 16),
                    Text(handler, "onFailure") == "block" ? ChangeFailureMode.Block : ChangeFailureMode.Skip)
                : new ManifestInvalid("a change handler needs a database"),
            "queue" => Text(handler, "queue") is { Length: > 0 } queue
                ? (HandlerTrigger)new QueueTrigger(queue, Math.Clamp(Number(handler, "concurrency") ?? 1, 1, 16))
                : new ManifestInvalid("a queue handler needs a queue"),
            "job" => (HandlerTrigger)new JobTrigger(),
            _ => new ManifestInvalid($"trigger {trigger ?? "(missing)"} is not known"),
        };
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static List<string> Strings(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.String).Select(static item => item.GetString()!).Distinct().Take(256)]
            : [];

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex HandlerName();

    private readonly union TriggerRead(HandlerTrigger, ManifestInvalid);
}
