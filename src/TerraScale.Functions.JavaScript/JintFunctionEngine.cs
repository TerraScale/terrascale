using System.Globalization;
using System.Reflection;
using System.Text;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.JavaScript;

public sealed class JintFunctionEngine : IFunctionEngine
{
    public const long MaxModuleBytes = 10L * 1024 * 1024;
    public const long MaxLineMapBytes = 16L * 1024 * 1024;
    public const int MaxConcurrentHostCalls = RunState.MaxConcurrentHostCalls;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string Version = typeof(Engine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown";

    public FunctionLanguage Language => FunctionLanguage.JavaScript;

    public string? RestartReason => null;

    public FunctionEngineDescription Describe() => new(
        MaxConcurrentHostCalls,
        $"call depth of MaxStackBytes / {Invocation.StackBytesPerCall} bytes ({Invocation.MinCallDepth} to {Invocation.MaxCallDepth} calls), with the native stack guard as a backstop",
        "live managed heap of the runner above its level when the invocation starts, confirmed after a full collection",
        true,
        "Jint " + Version);

    public void Dispose()
    {
    }

    public ValueTask<FunctionPrepareOutcome> PrepareAsync(FunctionArtifact artifact, string projectId, FunctionBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(budget);
        return ValueTask.FromResult(Prepare(artifact, budget, cancellationToken));
    }

    public ValueTask<FunctionRunOutcome> RunAsync(PreparedFunction prepared, FunctionInvocation invocation, IFunctionHost host, FunctionBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(budget);
        if (prepared is not JavaScriptFunction function)
        {
            return ValueTask.FromResult<FunctionRunOutcome>(new FunctionFailed(new EngineFault("the prepared function does not belong to the JavaScript engine"), FunctionUsage.None, []));
        }

        if (Input(invocation.Event) is not var (trigger, input))
        {
            return ValueTask.FromResult<FunctionRunOutcome>(new FunctionUnavailable("trigger_unsupported", "this server runs only call, queue, schedule, and http handlers of JavaScript functions", TimeSpan.FromSeconds(30)));
        }

        using var run = new Invocation(function.Module, budget, host, cancellationToken);
        return ValueTask.FromResult(run.Run(invocation, trigger, input));
    }

    private static FunctionPrepareOutcome Prepare(FunctionArtifact artifact, FunctionBudget budget, CancellationToken cancellationToken)
    {
        if (artifact.Language != FunctionLanguage.JavaScript)
        {
            return Failed("wrong_language", "the artifact is not a JavaScript function");
        }

        if (artifact.Module is not { } part)
        {
            return Failed("module_missing", "the artifact has no module part");
        }

        if (part.Bytes.Length > MaxModuleBytes)
        {
            return Failed("module_too_large", $"the module is {part.Bytes.Length} bytes; the limit is {MaxModuleBytes} bytes");
        }

        if (Decode(part.Bytes) is not { } source)
        {
            return Failed("module_encoding", "the module is not valid UTF-8");
        }

        var map = artifact.LineMap is { } lineMap && lineMap.Bytes.Length <= MaxLineMapBytes && Decode(lineMap.Bytes) is { } mapText ? SourceMap.Parse(mapText) : null;
        var file = Path.GetFileName(part.Name) is { Length: > 0 } name ? name : "module.js";
        switch (ModuleSource.Parse(file, source, map))
        {
            case ModuleSyntaxError syntax:
                var location = SourceMap.Locate(map, file, syntax.Line, syntax.Column, file);
                return new FunctionBuildFailed([new FunctionDiagnostic(FunctionDiagnosticSeverity.Error, "syntax_error", ErrorMapper.Clip(syntax.Message), location)]);
            case LoadedModule module:
                using (var load = new Invocation(module, budget, null, cancellationToken))
                {
                    return load.Load() switch
                    {
                        LoadedManifest manifest => new JavaScriptFunction(artifact.Sha256, module, manifest.Handlers, manifest.Json, (part.Bytes.Length * 8L) + (artifact.LineMap?.Bytes.Length ?? 0)),
                        FunctionBuildFailed failed => failed,
                        FunctionPrepareUnavailable unavailable => unavailable,
                    };
                }
        }

        return Failed("module_unreadable", "the module could not be read");
    }

    private static (string Trigger, JsValueFactory Input)? Input(FunctionEvent value) => value switch
    {
        CallEvent call => ("call", Json(call.ArgsJson)),
        QueueEvent queue => ("queue", engine => BuildQueueInput(engine, queue)),
        ScheduleEvent schedule => ("schedule", engine => BuildScheduleInput(engine, schedule)),
        HttpEvent http => ("http", engine => BuildHttpInput(engine, http)),
        TestEvent test => Input(test.Inner),
        ChangeEvent => null,
        JobEvent => null,
    };

    private static JsValue BuildHttpInput(Engine engine, HttpEvent http)
    {
        var path = string.IsNullOrEmpty(http.Path) ? "/" : http.Path.StartsWith('/') ? http.Path : "/" + http.Path;
        var query = http.Query.Count == 0
            ? string.Empty
            : "?" + string.Join('&', http.Query.Select(static pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        var raw = new JsObject(engine);
        raw.Set("url", "https://function.invalid" + path + query);
        raw.Set("method", http.Method);
        var headers = new JsValue[http.Headers.Count];
        for (var i = 0; i < http.Headers.Count; i++)
        {
            headers[i] = engine.Intrinsics.Array.ConstructFast([http.Headers[i].Key, http.Headers[i].Value]);
        }

        raw.Set("headers", engine.Intrinsics.Array.ConstructFast(headers));
        if (!http.Body.IsEmpty)
        {
            raw.Set("bodyBase64", Convert.ToBase64String(http.Body.Span));
        }

        var native = engine.GetValue("__native");
        return native is ObjectInstance obj && obj.Get("makeRequest") is ObjectInstance fn
            ? engine.Call(fn, JsValue.Undefined, [raw])
            : raw;
    }

    private static JsObject BuildScheduleInput(Engine engine, ScheduleEvent schedule)
    {
        var root = new JsObject(engine);
        root.Set("schedule", schedule.Schedule);
        root.Set("scheduledAt", schedule.ScheduledAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        root.Set("fireId", schedule.FireId);
        return root;
    }

    private static JsObject BuildQueueInput(Engine engine, QueueEvent queue)
    {
        var root = new JsObject(engine);
        root.Set("queue", queue.Queue);
        root.Set("messageId", queue.MessageId);
        root.Set("id", queue.MessageId);
        var payload = queue.PayloadJson.IsEmpty ? JsValue.Null : Natives.FromJson(engine, queue.PayloadJson.Span);
        root.Set("payload", payload);
        root.Set("body", payload);
        root.Set("attempt", queue.Attempt);
        root.Set("enqueuedAt", queue.EnqueuedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        var items = queue.Messages is { Count: > 0 } batch
            ? batch
            : [new QueueBatchItem(queue.MessageId, queue.PayloadJson, queue.Attempt, queue.EnqueuedAt)];
        var values = new JsValue[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var entry = new JsObject(engine);
            entry.Set("id", item.MessageId);
            entry.Set("messageId", item.MessageId);
            var itemPayload = item.PayloadJson.IsEmpty ? JsValue.Null : Natives.FromJson(engine, item.PayloadJson.Span);
            entry.Set("payload", itemPayload);
            entry.Set("body", itemPayload);
            entry.Set("attempt", item.Attempt);
            entry.Set("enqueuedAt", item.EnqueuedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            if (item.Group is { } group)
            {
                entry.Set("group", group);
            }

            values[i] = entry;
        }

        root.Set("messages", engine.Intrinsics.Array.ConstructFast(values));
        return root;
    }

    private static JsValueFactory Json(ReadOnlyMemory<byte> json) => engine => json.IsEmpty ? JsValue.Undefined : Natives.FromJson(engine, json.Span);

    private static string? Decode(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            var span = bytes.Span;
            if (span.StartsWith("\uFEFF"u8))
            {
                span = span[3..];
            }

            return StrictUtf8.GetString(span);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static FunctionBuildFailed Failed(string code, string message) =>
        new([new FunctionDiagnostic(FunctionDiagnosticSeverity.Error, code, message, null)]);
}

internal sealed class JavaScriptFunction(string sha256, LoadedModule module, IReadOnlyList<string> exports, byte[] manifest, long bytes) : PreparedFunction
{
    public LoadedModule Module { get; } = module;

    public override string Sha256 => sha256;

    public override long ApproximateBytes => bytes;

    public override IReadOnlyList<string> Exports => exports;

    public override ReadOnlyMemory<byte> ManifestJson => manifest;

    protected override void Dispose(bool disposing)
    {
    }
}
