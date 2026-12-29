using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Analytics;
using TerraScale.Server.Features.Hosting.Observe.CustomMetrics;
using TerraScale.Server.Features.Hosting.Observe.Traces;

namespace TerraScale.Server.Features.Hosting.Observe;

internal sealed class TelemetryModule : IAppHostModule
{
    public const string ModuleName = "ts_telemetry";
    public const int MaxPerOpPerInvocation = 50;
    private const int MaxTypeBytes = 128;
    private const int MaxStackBytes = 16 * 1024;
    private const int MaxFingerprintEntries = 16;
    private const int MaxFingerprintItemBytes = 128;
    private const int MaxEventNameLength = 64;

    private static readonly JsonElement EmptyObject = ParseJson("{}");
    private static readonly JsonElement EmptyErrorAnswer = ParseJson("{\"id\":\"\"}");
    private static readonly ConditionalWeakTable<AppInvocation, InvocationBudget> Budgets = [];

    private readonly CustomMetricsAggregator _metrics;
    private readonly TimeProvider _time;
    private readonly IAppTelemetryErrorSink? _errorSink;
    private readonly IAppAnalyticsSink? _analyticsSink;
    private readonly IAppTelemetryEventSink? _eventSink;

    private long _acceptedErrors;
    private long _droppedErrors;
    private long _acceptedEvents;
    private long _droppedEvents;
    private long _acceptedMetrics;
    private long _droppedMetrics;

    public TelemetryModule(
        CustomMetricsAggregator metrics,
        TimeProvider time,
        IAppTelemetryErrorSink? errorSink = null,
        IAppAnalyticsSink? analyticsSink = null,
        IAppTelemetryEventSink? eventSink = null)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(time);
        _metrics = metrics;
        _time = time;
        _errorSink = errorSink;
        _analyticsSink = analyticsSink;
        _eventSink = eventSink;
    }

    public string Name => ModuleName;

    public long AcceptedErrors => Interlocked.Read(ref _acceptedErrors);
    public long DroppedErrors => Interlocked.Read(ref _droppedErrors);
    public long AcceptedEvents => Interlocked.Read(ref _acceptedEvents);
    public long DroppedEvents => Interlocked.Read(ref _droppedEvents);
    public long AcceptedMetrics => Interlocked.Read(ref _acceptedMetrics);
    public long DroppedMetrics => Interlocked.Read(ref _droppedMetrics);

    public ValueTask<HostCallResult> CallAsync(
        AppInvocation invocation,
        HostRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Timeout());
        }

        if (request.Meta.ValueKind != JsonValueKind.Object)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("Telemetry request meta must be an object."));
        }

        var result = request.Op switch
        {
            "captureError" => HandleCaptureError(invocation, request.Meta),
            "event" => HandleEvent(invocation, request.Meta),
            "span" => HandleSpan(invocation, request.Meta),
            "metric" => HandleMetric(invocation, request.Meta),
            _ => HostFailure.Invalid("Unsupported telemetry operation."),
        };
        return ValueTask.FromResult(result);
    }

    private HostCallResult HandleCaptureError(AppInvocation invocation, JsonElement meta)
    {
        if (!TryReadRequiredString(meta, "type", out var rawType))
        {
            return HostFailure.Invalid("captureError requires a non-empty type string.");
        }

        if (!TryReadRequiredString(meta, "message", out var rawMessage))
        {
            return HostFailure.Invalid("captureError requires a non-empty message string.");
        }

        var level = "error";
        if (meta.TryGetProperty("level", out var levelEl) && levelEl.ValueKind != JsonValueKind.Null)
        {
            if (levelEl.ValueKind != JsonValueKind.String)
            {
                return HostFailure.Invalid("captureError level must be error or warn.");
            }

            var rawLevel = levelEl.GetString();
            if (string.Equals(rawLevel, "error", StringComparison.OrdinalIgnoreCase))
            {
                level = "error";
            }
            else if (string.Equals(rawLevel, "warn", StringComparison.OrdinalIgnoreCase))
            {
                level = "warn";
            }
            else
            {
                return HostFailure.Invalid("captureError level must be error or warn.");
            }
        }

        string? stack = null;
        if (meta.TryGetProperty("stack", out var stackEl) && stackEl.ValueKind != JsonValueKind.Null)
        {
            if (stackEl.ValueKind != JsonValueKind.String)
            {
                return HostFailure.Invalid("captureError stack must be a string.");
            }

            stack = AppLogScrubber.SanitizeMessage(AppSecretRedaction.Clean(invocation, stackEl.GetString() ?? string.Empty), MaxStackBytes);
        }

        List<string>? fingerprint = null;
        if (meta.TryGetProperty("fingerprint", out var fpEl) && fpEl.ValueKind != JsonValueKind.Null)
        {
            if (fpEl.ValueKind != JsonValueKind.Array)
            {
                return HostFailure.Invalid("captureError fingerprint must be an array of strings.");
            }

            fingerprint = [];
            foreach (var item in fpEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    return HostFailure.Invalid("captureError fingerprint entries must be strings.");
                }

                if (fingerprint.Count >= MaxFingerprintEntries)
                {
                    break;
                }

                var clean = AppLogScrubber.SanitizeMessage(AppSecretRedaction.Clean(invocation, item.GetString() ?? string.Empty), MaxFingerprintItemBytes);
                if (clean.Length > 0)
                {
                    fingerprint.Add(clean);
                }
            }
        }

        IReadOnlyDictionary<string, string>? tags = null;
        if (meta.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind != JsonValueKind.Null)
        {
            if (tagsEl.ValueKind != JsonValueKind.Object)
            {
                return HostFailure.Invalid("captureError tags must be an object.");
            }

            tags = ExtractScrubbedMap(invocation, tagsEl, AppLogScrubber.MaxFieldCount);
        }

        IReadOnlyDictionary<string, string>? extra = null;
        if (meta.TryGetProperty("extra", out var extraEl) && extraEl.ValueKind != JsonValueKind.Null)
        {
            if (extraEl.ValueKind != JsonValueKind.Object)
            {
                return HostFailure.Invalid("captureError extra must be an object.");
            }

            extra = ExtractScrubbedMap(invocation, extraEl, AppLogScrubber.MaxFieldCount);
        }

        if (invocation.Manifest.Observability is { Errors: false })
        {
            Interlocked.Increment(ref _droppedErrors);
            return new HostAnswer(EmptyErrorAnswer);
        }

        var budget = Budgets.GetOrCreateValue(invocation);
        if (Interlocked.Increment(ref budget.Errors) > MaxPerOpPerInvocation)
        {
            Interlocked.Increment(ref _droppedErrors);
            return new HostAnswer(EmptyErrorAnswer);
        }

        var cleanType = AppLogScrubber.SanitizeMessage(AppSecretRedaction.Clean(invocation, rawType), MaxTypeBytes);
        var cleanMessage = AppLogScrubber.SanitizeMessage(AppSecretRedaction.Clean(invocation, rawMessage), AppLogScrubber.MaxMessageBytes);
        AppTraceRecorder.MarkCapturedError(invocation.Trace);

        var captured = new AppCapturedError(
            Key: invocation.Key,
            Version: invocation.Version,
            Trigger: invocation.Trigger,
            InvocationId: invocation.Id,
            TraceId: invocation.Trace?.TraceId,
            TenantId: invocation.Tenant?.Id,
            UserId: invocation.User?.Id,
            Type: cleanType,
            Message: cleanMessage,
            Stack: stack,
            Level: level,
            Fingerprint: fingerprint,
            Tags: tags,
            Extra: extra,
            OccurredAt: _time.GetUtcNow());

        var eventId = string.Empty;
        if (_errorSink is not null)
        {
            try
            {
                eventId = _errorSink.Capture(captured) ?? string.Empty;
            }
            catch (Exception)
            {
                eventId = string.Empty;
            }
        }
        else
        {
            eventId = Guid.NewGuid().ToString("N");
        }

        Interlocked.Increment(ref _acceptedErrors);
        var answer = JsonSerializer.SerializeToElement(new CaptureErrorAnswer(eventId), HostingJson.Options);
        return new HostAnswer(answer);
    }

    private HostCallResult HandleEvent(AppInvocation invocation, JsonElement meta)
    {
        if (!TryReadRequiredString(meta, "name", out var rawName))
        {
            return HostFailure.Invalid("event requires a non-empty name string.");
        }

        var cleanName = AppLogScrubber.EscapeAndTruncateUtf8(
            AppLogScrubber.ScrubText(AppSecretRedaction.Clean(invocation, rawName.Trim())),
            MaxEventNameLength);
        if (cleanName.Length == 0)
        {
            return HostFailure.Invalid("event requires a valid name.");
        }

        IReadOnlyDictionary<string, string>? props = null;
        if (meta.TryGetProperty("properties", out var propsEl) && propsEl.ValueKind != JsonValueKind.Null)
        {
            if (propsEl.ValueKind != JsonValueKind.Object)
            {
                return HostFailure.Invalid("event properties must be an object.");
            }

            props = ExtractScrubbedMap(invocation, propsEl, AppLogScrubber.MaxFieldCount);
        }

        var budget = Budgets.GetOrCreateValue(invocation);
        if (Interlocked.Increment(ref budget.Events) > MaxPerOpPerInvocation)
        {
            Interlocked.Increment(ref _droppedEvents);
            return new HostAnswer(EmptyObject);
        }

        var now = _time.GetUtcNow();
        if (_analyticsSink is not null)
        {
            try
            {
                _analyticsSink.RecordServerEvent(invocation.Key, invocation.Tenant?.Id, cleanName, props);
            }
            catch (Exception)
            {
            }
        }

        if (_eventSink is not null)
        {
            try
            {
                _eventSink.Record(
                    invocation.Key,
                    invocation.Version,
                    invocation.Trigger,
                    invocation.Id,
                    invocation.Trace?.TraceId,
                    invocation.Tenant?.Id,
                    invocation.User?.Id,
                    cleanName,
                    props,
                    now);
            }
            catch (Exception)
            {
            }
        }

        Interlocked.Increment(ref _acceptedEvents);
        return new HostAnswer(EmptyObject);
    }

    private static readonly JsonElement SpanAccepted = ParseJson("{\"accepted\":true}");
    private static readonly JsonElement SpanDropped = ParseJson("{\"accepted\":false}");

    private static HostCallResult HandleSpan(AppInvocation invocation, JsonElement meta)
    {
        if (!TryReadRequiredString(meta, "name", out var name)
            || !TryReadMicros(meta, "startAgoUs", out var age)
            || !TryReadMicros(meta, "durationUs", out var duration))
        {
            return HostFailure.Invalid("span requires name, startAgoUs and durationUs.");
        }

        if (!IsSpanLabel(name) || AppSecretRedaction.Clean(invocation, name) != name || age is < 0 or > 1_800_000_000 || duration < 0 || duration > age)
        {
            return new HostAnswer(SpanDropped);
        }

        string? parent = null;
        if (meta.TryGetProperty("parent", out var parentValue) && parentValue.ValueKind != JsonValueKind.Null)
        {
            if (!TryReadRequiredString(meta, "parent", out parent) || !IsSpanLabel(parent) || AppSecretRedaction.Clean(invocation, parent) != parent)
            {
                return new HostAnswer(SpanDropped);
            }
        }

        Dictionary<string, string>? attributes = null;
        if (meta.TryGetProperty("attributes", out var fields) && fields.ValueKind != JsonValueKind.Null)
        {
            if (fields.ValueKind != JsonValueKind.Object)
            {
                return new HostAnswer(SpanDropped);
            }

            attributes = new(StringComparer.Ordinal);
            foreach (var field in fields.EnumerateObject())
            {
                if (attributes.Count >= 8 || field.Name.Length > 32 || !IsSpanLabel(field.Name) || AppSecretRedaction.Clean(invocation, field.Name) != field.Name
                    || field.Value.ValueKind != JsonValueKind.String || field.Value.GetString() is not { } value
                    || Encoding.UTF8.GetByteCount(value) > 64
                    || !attributes.TryAdd(field.Name, AppLogScrubber.SanitizeFieldValue(field.Name, AppSecretRedaction.Clean(invocation, value))))
                {
                    return new HostAnswer(SpanDropped);
                }
            }
        }

        var accepted = AppTraceRecorder.TryAddGuestSpan(invocation.Trace, name, age, duration, parent, attributes);
        return new HostAnswer(accepted ? SpanAccepted : SpanDropped);
    }

    private static bool IsSpanLabel(string name) =>
        name.Length is > 0 and <= 64 && char.IsAsciiLetter(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':')
        && AppLogScrubber.ScrubText(name) == name;

    private static bool TryReadMicros(JsonElement meta, string key, out long value)
    {
        value = 0;
        return meta.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number
            && field.TryGetInt64(out value);
    }

    private HostCallResult HandleMetric(AppInvocation invocation, JsonElement meta)
    {
        if (!TryReadRequiredString(meta, "name", out var rawName)
            || AppSecretRedaction.Clean(invocation, rawName) != rawName
            || !CustomMetricValidation.TryNormalizeName(rawName, out var metricName))
        {
            return HostFailure.Invalid("metric name must start with a letter and use at most 64 letters, digits, _, ., : or -.");
        }

        if (!TryReadRequiredString(meta, "kind", out var rawKind)
            || !CustomMetricKindCodec.TryParse(rawKind, out var kind))
        {
            return HostFailure.Invalid("metric kind must be count, gauge or distribution.");
        }

        if (!meta.TryGetProperty("value", out var valueEl)
            || valueEl.ValueKind != JsonValueKind.Number
            || !valueEl.TryGetDouble(out var value)
            || !CustomMetricValidation.IsSafeSample(value))
        {
            return HostFailure.Invalid("metric value must be finite with magnitude at most 1e288.");
        }

        if (kind == CustomMetricKind.Count && value < 0)
        {
            return HostFailure.Invalid("count metric value must be non-negative.");
        }

        Dictionary<string, string>? tags = null;
        if (meta.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind != JsonValueKind.Null)
        {
            if (tagsEl.ValueKind != JsonValueKind.Object)
            {
                return HostFailure.Invalid("metric tags must be an object.");
            }

            tags = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in tagsEl.EnumerateObject())
            {
                if (tags.Count >= CustomMetricsConfig.DefaultMaxTagsPerMetric)
                {
                    break;
                }

                var rawVal = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                    JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                    _ => prop.Value.GetRawText(),
                };
                tags[AppSecretRedaction.Clean(invocation, prop.Name)] = AppSecretRedaction.Clean(invocation, rawVal);
            }
        }

        var budget = Budgets.GetOrCreateValue(invocation);
        if (Interlocked.Increment(ref budget.Metrics) > MaxPerOpPerInvocation)
        {
            Interlocked.Increment(ref _droppedMetrics);
            return new HostAnswer(EmptyObject);
        }

        if (_metrics.Record(invocation.Key, metricName, kind, value, tags, invocation.Id, invocation.Version))
        {
            Interlocked.Increment(ref _acceptedMetrics);
        }
        else
        {
            Interlocked.Increment(ref _droppedMetrics);
        }

        return new HostAnswer(EmptyObject);
    }

    private static bool TryReadRequiredString(JsonElement meta, string property, out string value)
    {
        if (meta.TryGetProperty(property, out var element)
            && element.ValueKind == JsonValueKind.String
            && element.GetString() is { Length: > 0 } text
            && !string.IsNullOrWhiteSpace(text))
        {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static Dictionary<string, string>? ExtractScrubbedMap(AppInvocation invocation, JsonElement obj, int maxCount)
    {
        Dictionary<string, string>? result = null;
        var count = 0;
        foreach (var prop in obj.EnumerateObject())
        {
            if (count >= maxCount)
            {
                break;
            }

            var key = AppLogScrubber.SanitizeFieldName(AppSecretRedaction.Clean(invocation, prop.Name));
            if (key.Length == 0)
            {
                continue;
            }

            string value;
            if (AppLogScrubber.IsSecretFieldName(prop.Name))
            {
                value = AppLogScrubber.Redacted;
            }
            else
            {
                var rawVal = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                    JsonValueKind.Null or JsonValueKind.Undefined => "null",
                    _ => prop.Value.GetRawText(),
                };
                value = AppLogScrubber.EscapeAndTruncateUtf8(
                    AppLogScrubber.ScrubText(AppSecretRedaction.Clean(invocation, rawVal)),
                    AppLogScrubber.MaxFieldValueBytes);
            }

            result ??= new Dictionary<string, string>(StringComparer.Ordinal);
            result[key] = value;
            count++;
        }

        return result;
    }

    private static JsonElement ParseJson(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private sealed record CaptureErrorAnswer(string Id);

    private sealed class InvocationBudget
    {
        public int Errors;
        public int Events;
        public int Metrics;
    }
}
