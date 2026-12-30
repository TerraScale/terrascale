using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using TerraScale.Functions.Model;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.JavaScript;

internal sealed record LoadedManifest(byte[] Json, IReadOnlyList<string> Handlers);

internal readonly union LoadOutcome(LoadedManifest, FunctionBuildFailed, FunctionPrepareUnavailable);

internal sealed class Invocation : IDisposable
{
    public const int StackBytesPerCall = 256;
    public const int MinCallDepth = 64;
    public const int MaxCallDepth = 10_000;
    private const string StackOverflowMessage = "Maximum call stack size exceeded";
    private static readonly string[] Removed = ["__native", "SharedArrayBuffer", "Atomics", "ShadowRealm", "FinalizationRegistry", "WebAssembly"];

    private readonly LoadedModule module;
    private readonly FunctionBudget budget;
    private readonly RunState state;
    private readonly CancellationToken cancellation;
    private readonly long started = Stopwatch.GetTimestamp();
    private CpuConstraint? cpu;
    private HeapConstraint? heap;
    private JsObject? native;

    public Invocation(LoadedModule module, FunctionBudget budget, IFunctionHost? host, CancellationToken cancellation)
    {
        this.module = module;
        this.budget = budget;
        this.cancellation = cancellation;
        state = new RunState(host, budget, module, cancellation);
    }

    public static int CallDepth(long maxStackBytes) => (int)Math.Clamp(maxStackBytes / StackBytesPerCall, MinCallDepth, MaxCallDepth);

    public void Dispose() => state.Dispose();

    public LoadOutcome Load()
    {
        try
        {
            var engine = Build(budget.PrepareTime);
            var reader = engine.Modules.Import(ModuleSource.ManifestSpecifier);
            var exports = engine.Modules.Import(ModuleSource.MainSpecifier);
            var manifest = Natives.ToJson(engine, engine.Call(reader.Get("readManifest"), JsValue.Undefined, [exports])).ToArray();
            heap!.Measure(true);
            return ManifestReader.Read(manifest) switch
            {
                FunctionManifest read => new LoadedManifest(manifest, [.. read.Handlers.Select(static handler => handler.Name)]),
                ManifestInvalid invalid => Failed("manifest_invalid", invalid.Message, null),
            };
        }
        catch (JavaScriptException thrown)
        {
            var error = ErrorMapper.FromValue(thrown.Error, ThrownKind.Plain, module, thrown.JavaScriptStackTrace);
            var code = error.Stack.Count > 0 && error.Stack[0].Location is { File: ModuleSource.ManifestSpecifier } ? "manifest_invalid" : "module_threw";
            return Failed(code, $"{error.Name}: {error.Message}", ErrorMapper.TopUserLocation(error.Stack));
        }
        catch (LimitBreach breach)
        {
            return Failed("load_limit", $"loading the function exceeded its {Words(breach.Kind)} limit", Here());
        }
        catch (RecursionDepthOverflowException)
        {
            return Failed("load_limit", "loading the function exceeded its stack limit", Here());
        }
        catch (InsufficientExecutionStackException)
        {
            return Failed("load_limit", "loading the function exceeded its stack limit", Here());
        }
        catch (ModuleImportRefused refused)
        {
            return Failed("import_refused", refused.Message, null);
        }
        catch (RegexMatchTimeoutException)
        {
            return Failed("load_limit", "a regular expression ran too long while the function was loaded", Here());
        }
        catch (Exception error) when (Cancelled(error))
        {
            return new FunctionPrepareUnavailable("cancelled", "preparing the function was cancelled", TimeSpan.FromSeconds(1));
        }
        finally
        {
            state.Close();
        }
    }

    public FunctionRunOutcome Run(FunctionInvocation invocation, string trigger, JsValueFactory input)
    {
        try
        {
            return Execute(invocation, trigger, input);
        }
        catch (JavaScriptException thrown)
        {
            return Rejection(thrown.Error, thrown.JavaScriptStackTrace);
        }
        catch (LimitBreach breach)
        {
            return Failed(new LimitExceeded(breach.Kind, breach.Limit, breach.Observed));
        }
        catch (RecursionDepthOverflowException)
        {
            return Failed(StackLimit());
        }
        catch (InsufficientExecutionStackException)
        {
            return Failed(StackLimit());
        }
        catch (RegexMatchTimeoutException)
        {
            return Failed(new LimitExceeded("cpu", (long)budget.Cpu.TotalMilliseconds, (long)(cpu?.Used.TotalMilliseconds ?? 0)));
        }
        catch (ModuleImportRefused refused)
        {
            return Failed(new UserCodeError("ImportError", refused.Message, []));
        }
        catch (Exception error) when (Cancelled(error))
        {
            return Failed(new Cancelled("cancelled"));
        }
        finally
        {
            state.FlushDroppedLogs();
            state.Close();
        }
    }

    private FunctionRunOutcome Execute(FunctionInvocation invocation, string trigger, JsValueFactory input)
    {
        var engine = Build(budget.Cpu);
        var exports = engine.Modules.Import(ModuleSource.MainSpecifier);
        if (engine.Call(native!.Get("resolveExport"), JsValue.Undefined, [exports, invocation.Export]) is not ObjectInstance target)
        {
            return Failed(new UserCodeError("TypeError", $"the module has no handler named {invocation.Export}", []));
        }

        var context = engine.Call(native.Get("makeContext"), JsValue.Undefined, [Info(engine, invocation), trigger]);
        var returned = engine.Call(target.Get("fn"), target.Get("self"), [context, input(engine)]);
        var tracked = (ObjectInstance)engine.Call(native.Get("track"), JsValue.Undefined, [returned]);
        engine.Advanced.ProcessTasks();
        while (!TypeConverter.ToBoolean(tracked.Get("done")))
        {
            if (!state.HasPendingWork)
            {
                return Failed(new UserCodeError("Error", "the handler's promise can never settle: it awaits something that nothing will resolve", []));
            }

            state.Pump();
            engine.Advanced.ProcessTasks();
        }

        var value = tracked.Get("value");
        if (!TypeConverter.ToBoolean(tracked.Get("ok")))
        {
            return Rejection(value, null);
        }

        if (trigger == "http")
        {
            var encoded = (ObjectInstance)engine.Call(native.Get("readHttpResponse"), JsValue.Undefined, [value]);
            var status = Math.Clamp((int)TypeConverter.ToNumber(encoded.Get("status")), 200, 599);
            var headers = new List<KeyValuePair<string, string>>();
            if (encoded.Get("headers") is JsArray list)
            {
                for (uint i = 0; i < list.Length; i++)
                {
                    if (list[i] is JsArray pair && pair.Length == 2)
                    {
                        headers.Add(new(TypeConverter.ToString(pair[0]), TypeConverter.ToString(pair[1])));
                    }
                }
            }

            var bodyText = encoded.Get("bodyBase64") is JsString b64 ? b64.ToString() : string.Empty;
            var body = Array.Empty<byte>();
            if (bodyText.Length > 0)
            {
                var buffer = new byte[(bodyText.Length * 3 / 4) + 3];
                if (!Convert.TryFromBase64String(bodyText, buffer, out var written))
                {
                    return Failed(new UserCodeError("TypeError", "the HTTP response body could not be encoded", []));
                }

                body = buffer[..written];
            }
            if (body.Length > budget.MaxResponseBytes)
            {
                return Failed(new LimitExceeded("response_size", budget.MaxResponseBytes, body.Length));
            }

            return new FunctionCompleted(ReadOnlyMemory<byte>.Empty, new FunctionHttpResult(status, headers, body), Usage(), []);
        }

        var json = Natives.ToJson(engine, value);
        if (json.Length > budget.MaxResponseBytes)
        {
            return Failed(new LimitExceeded("response_size", budget.MaxResponseBytes, json.Length));
        }

        return new FunctionCompleted(json, null, Usage(), []);
    }

    private Engine Build(TimeSpan cpuBudget)
    {
        cpu = new CpuConstraint(cpuBudget);
        heap = new HeapConstraint(budget.MemoryBytes, HeapConstraint.Baseline());
        var engine = new Engine(options =>
        {
            options.Strict = true;
            options.Interop.Enabled = false;
            options.Host.StringCompilationAllowed = false;
            options.Constraints.StackOverflowGuard = true;
            options.Constraints.MaxArraySize = (uint)Math.Clamp(budget.MemoryBytes / 16, 1024, 16L * 1024 * 1024);
            options.Constraints.RegexTimeout = TimeSpan.FromMilliseconds(Math.Clamp(cpuBudget.TotalMilliseconds, 10, 1000));
            options.Culture = CultureInfo.InvariantCulture;
            options.TimeZone = TimeZoneInfo.Utc;
            options.TimeSystem = new HostTimeSystem(state);
            _ = options.LimitRecursion(CallDepth(budget.MaxStackBytes))
                .CancellationToken(cancellation)
                .Constraint(cpu)
                .Constraint(heap)
                .EnableModules(new FunctionModuleLoader(module));
        });
        state.Engine = engine;
        native = Natives.Install(engine, state);
        engine.SetValue("__native", native);
        _ = engine.Evaluate(ModuleSource.Web);
        _ = engine.Evaluate(ModuleSource.Context);
        foreach (var name in Removed)
        {
            _ = engine.Global.Delete(name);
        }

        _ = native.PreventExtensions();
        cpu.Restart();
        return engine;
    }

    private FunctionRunOutcome Rejection(JsValue thrown, string? fallbackStack)
    {
        var kind = native is not null && state.Engine is { } engine
            ? TypeConverter.ToString(engine.Call(native.Get("classify"), JsValue.Undefined, [thrown])) switch
            {
                "user" => ThrownKind.User,
                "host" => ThrownKind.Host,
                _ => ThrownKind.Plain,
            }
            : ThrownKind.Plain;
        var error = ErrorMapper.FromValue(thrown, kind, module, fallbackStack);
        return error.Kind switch
        {
            ThrownKind.User => new FunctionRejected(error.Code.Length > 0 ? error.Code : "user_error", error.Message, error.Status is >= 400 and <= 499 ? error.Status : 400, Usage(), []),
            ThrownKind.Host => Failed(new HostCallFailed(error.Capability.Length > 0 ? error.Capability : "host", error.Code.Length > 0 ? error.Code : "failed", error.Message)),
            ThrownKind.Plain when error.Name == "RangeError" && error.Message.Contains(StackOverflowMessage, StringComparison.Ordinal) => Failed(StackLimit()),
            ThrownKind.Plain => Failed(new UserCodeError(error.Name, error.Message, error.Stack)),
            _ => throw new ArgumentOutOfRangeException(nameof(thrown)),
        };
    }

    private LimitExceeded StackLimit() => new("stack", budget.MaxStackBytes, budget.MaxStackBytes + 1);

    private FunctionFailed Failed(FunctionFailure failure) => new(failure, Usage(), []);

    private static FunctionBuildFailed Failed(string code, string message, FunctionSourceLocation? location) =>
        new([new FunctionDiagnostic(FunctionDiagnosticSeverity.Error, code, ErrorMapper.Clip(message), location)]);

    private FunctionSourceLocation? Here() =>
        state.Engine is { } engine ? ErrorMapper.CallerLocation(engine.Advanced.StackTrace, module) : null;

    private FunctionUsage Usage()
    {
        heap?.Observe();
        return new(Stopwatch.GetElapsedTime(started), cpu?.Used ?? TimeSpan.Zero, Math.Max(0, heap?.Peak ?? 0), state.HostCalls, 0, 0, 0, state.LogBytes);
    }

    private bool Cancelled(Exception error) =>
        error is ExecutionCanceledException || (error is OperationCanceledException && cancellation.IsCancellationRequested);

    private static string Words(string kind) => kind.Replace('_', ' ');

    private static JsObject Info(Engine engine, FunctionInvocation invocation)
    {
        var info = new JsObject(engine);
        info.Set("invocationId", invocation.InvocationId);
        info.Set("attempt", invocation.Attempt);
        info.Set("functionName", invocation.FunctionName);
        info.Set("versionId", invocation.VersionId);
        info.Set("callDepth", invocation.CallDepth);
        info.Set("startedAt", invocation.StartedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        var settings = new JsObject(engine);
        foreach (var (name, value) in invocation.Settings)
        {
            settings.Set(name, value);
        }

        info.Set("settings", settings);
        return info;
    }
}

internal delegate JsValue JsValueFactory(Engine engine);

internal sealed class HostTimeSystem(RunState state) : ITimeSystem
{
    private readonly DefaultTimeSystem inner = new(TimeZoneInfo.Utc, CultureInfo.InvariantCulture);

    public TimeZoneInfo DefaultTimeZone => TimeZoneInfo.Utc;

    public DateTimeOffset GetUtcNow() => state.Now();

    public bool TryParse(string date, out long epochMilliseconds) => inner.TryParse(date, out epochMilliseconds);

    public TimeSpan GetUtcOffset(long epochMilliseconds) => inner.GetUtcOffset(epochMilliseconds);
}
