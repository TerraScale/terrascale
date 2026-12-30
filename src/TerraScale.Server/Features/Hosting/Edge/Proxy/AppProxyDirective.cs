using System.Buffers;
using System.Globalization;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Observe.Errors;
using TerraScale.Server.Features.Hosting.Observe.Traces;

namespace TerraScale.Server.Features.Hosting.Edge.Proxy;

internal sealed partial class AppProxyDirective : IAppDirective
{
    private static readonly byte[] HeartbeatBytes = ": heartbeat\n\n"u8.ToArray();
    private static readonly byte[] DoubleNewlineBytes = "\n\n"u8.ToArray();

    private readonly IAppOutbound outbound;
    private readonly IAppEdgeInvoker invoker;
    private readonly AppLogStream appLogs;
    private readonly TimeProvider timeProvider;
    private readonly AppProxyOptions options;
    private readonly AppProxyLimiter limiter;
    private readonly ErrorSink? errorSink;

    public AppProxyDirective(
        IAppOutbound outbound,
        IAppEdgeInvoker invoker,
        AppLogStream appLogs,
        TimeProvider timeProvider,
        AppProxyOptions? options = null,
        ErrorSink? errorSink = null)
    {
        ArgumentNullException.ThrowIfNull(outbound);
        ArgumentNullException.ThrowIfNull(invoker);
        ArgumentNullException.ThrowIfNull(appLogs);
        ArgumentNullException.ThrowIfNull(timeProvider);
        this.outbound = outbound;
        this.invoker = invoker;
        this.appLogs = appLogs;
        this.timeProvider = timeProvider;
        this.options = options ?? AppProxyOptions.Default;
        this.errorSink = errorSink;
        limiter = new AppProxyLimiter(this.options.MaxConcurrentPerApp, this.options.MaxConcurrentPerUser);
    }

    public string Kind => "proxy";

    public async ValueTask ExecuteAsync(
        AppEdgeRequest request,
        JsonElement directive,
        AppCallOutput output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(output);

        var startTimestamp = timeProvider.GetTimestamp();
        var requestBytes = output.Body.Length;
        long responseBytes = 0;
        long eventCount = 0;
        var mode = "pipe";
        var status = 500;
        string? errorCode = null;
        var logLevel = AppLogLevel.Info;

        try
        {
            var parsedResult = ProxyDirectiveParser.Parse(directive, output.Body, options);
            var parsed = parsedResult switch
            {
                ParsedProxyDirective ok => ok,
                HostFailure => null,
            };
            if (parsedResult is HostFailure parseFailure)
            {
                status = parseFailure.Code == "limit_exceeded"
                    ? StatusCodes.Status413PayloadTooLarge
                    : StatusCodes.Status400BadRequest;
                errorCode = parseFailure.Code;
                logLevel = AppLogLevel.Warn;
                CaptureProxyError(request, parseFailure.Code, parseFailure.Message, status, mode);
                await WriteErrorAnswerAsync(request.Http.Response, status, parseFailure.Code, parseFailure.Message, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            mode = parsed!.Transform is null ? "pipe" : "transform";

            using var lease = limiter.TryAcquire(request.Key, request.User?.Id);
            if (lease is null)
            {
                status = StatusCodes.Status429TooManyRequests;
                errorCode = "limit_exceeded";
                logLevel = AppLogLevel.Warn;
                await WriteErrorAnswerAsync(
                        request.Http.Response,
                        status,
                        errorCode,
                        "Too many concurrent proxy streams.",
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            using var totalCts = new CancellationTokenSource(options.MaxTotalDuration, timeProvider);
            using var upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(
                request.Http.RequestAborted,
                cancellationToken,
                totalCts.Token);

            var outboundHeaders = WithTraceparent(parsed.Headers, parsed.SecretHeaders, request.Http);
            var outboundRequest = new AppOutboundRequest(
                request.Key,
                request.Manifest.FetchAllow,
                parsed.Method,
                parsed.Url,
                outboundHeaders,
                parsed.SecretHeaders,
                ClientCertificate: null,
                parsed.Body,
                options.DefaultHeaderTimeout);

            AppOutboundResult sent;
            try
            {
                sent = await outbound.SendAsync(outboundRequest, upstreamCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var cancelOutcome = ClassifyCancel(request.Http.RequestAborted, totalCts.Token);
                status = cancelOutcome.Status;
                errorCode = cancelOutcome.Code;
                logLevel = cancelOutcome.Level;
                if (!request.Http.RequestAborted.IsCancellationRequested && totalCts.Token.IsCancellationRequested)
                {
                    CaptureProxyError(request, cancelOutcome.Code, cancelOutcome.Message, cancelOutcome.Status, mode);
                }

                if (!request.Http.RequestAborted.IsCancellationRequested && !request.Http.Response.HasStarted)
                {
                    await WriteErrorAnswerAsync(
                            request.Http.Response,
                            cancelOutcome.Status,
                            cancelOutcome.Code,
                            cancelOutcome.Message,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                return;
            }

            var upstream = sent switch
            {
                HttpResponseMessage ok => ok,
                HostFailure => null,
            };
            if (sent is HostFailure sendFailure)
            {
                if (request.Http.RequestAborted.IsCancellationRequested)
                {
                    status = 499;
                    errorCode = "client_disconnected";
                    logLevel = AppLogLevel.Info;
                    return;
                }

                status = MapFailureStatus(sendFailure.Code);
                errorCode = sendFailure.Code;
                logLevel = AppLogLevel.Warn;
                if (sendFailure.Code is not ("limit_exceeded" or "quota_exceeded"))
                {
                    CaptureProxyError(request, sendFailure.Code, sendFailure.Message, status, mode);
                }

                await WriteErrorAnswerAsync(request.Http.Response, status, sendFailure.Code, sendFailure.Message, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            using (upstream!)
            {
                var state = new ProxyRunState(
                    request,
                    parsed,
                    upstream!,
                    upstreamCts,
                    totalCts.Token);

                if (parsed.Transform is null)
                {
                    await PipeAsync(state).ConfigureAwait(false);
                }
                else
                {
                    await TransformAsync(state).ConfigureAwait(false);
                }

                status = state.Status;
                responseBytes = state.ResponseBytes;
                eventCount = state.EventCount;
                errorCode = state.ErrorCode;
                logLevel = state.LogLevel;
            }
        }
        finally
        {
            var elapsed = timeProvider.GetElapsedTime(startTimestamp);
            var durationMs = (long)Math.Max(0, Math.Round(elapsed.TotalMilliseconds));
            var fields = new Dictionary<string, string>(6, StringComparer.Ordinal)
            {
                ["mode"] = mode,
                ["status"] = status.ToString(CultureInfo.InvariantCulture),
                ["durationMs"] = durationMs.ToString(CultureInfo.InvariantCulture),
                ["requestBytes"] = requestBytes.ToString(CultureInfo.InvariantCulture),
                ["responseBytes"] = responseBytes.ToString(CultureInfo.InvariantCulture),
            };
            if (mode == "transform")
            {
                fields["events"] = eventCount.ToString(CultureInfo.InvariantCulture);
            }

            if (errorCode is not null)
            {
                fields["errorCode"] = errorCode;
            }

            var message = errorCode is null ? "proxy completed" : "proxy failed";
            appLogs.RecordGuestLine(
                request.Key,
                logLevel,
                message,
                fields,
                request.Http.TraceIdentifier,
                request.Release.Release.Version, request.Tenant?.Id);
        }
    }

    private static IReadOnlyList<KeyValuePair<string, string>> WithTraceparent(
        IReadOnlyList<KeyValuePair<string, string>> headers,
        IReadOnlyList<KeyValuePair<string, string>> secretHeaders,
        HttpContext http)
    {
        if (HasHeader(headers, W3cTraceContext.HeaderName) || HasHeader(secretHeaders, W3cTraceContext.HeaderName))
        {
            return headers;
        }

        string traceparent;
        if (http.Items.TryGetValue(W3cTraceContext.HeaderName, out var active)
            && active is string activeTp
            && W3cTraceContext.TryParseTraceparent(activeTp, out _))
        {
            traceparent = activeTp;
        }
        else if (http.Response.Headers.TryGetValue(W3cTraceContext.HeaderName, out var respHeader)
            && W3cTraceContext.TryParseTraceparent(respHeader.ToString(), out _))
        {
            traceparent = respHeader.ToString();
        }
        else if (http.Request.Headers.TryGetValue(W3cTraceContext.HeaderName, out var reqHeader)
            && W3cTraceContext.TryParseTraceparent(reqHeader.ToString(), out var parsedReq))
        {
            traceparent = W3cTraceContext.FormatTraceparent(parsedReq.TraceId, W3cTraceContext.NewSpanId(), parsedReq.Sampled);
        }
        else
        {
            traceparent = W3cTraceContext.FormatTraceparent(W3cTraceContext.NewTraceId(), W3cTraceContext.NewSpanId(), false);
        }

        var copy = new List<KeyValuePair<string, string>>(headers.Count + 1);
        for (var i = 0; i < headers.Count; i++)
        {
            copy.Add(headers[i]);
        }

        copy.Add(new KeyValuePair<string, string>(W3cTraceContext.HeaderName, traceparent));
        return copy;
    }

    private static bool HasHeader(IReadOnlyList<KeyValuePair<string, string>> headers, string name)
    {
        for (var i = 0; i < headers.Count; i++)
        {
            if (string.Equals(headers[i].Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void CaptureProxyError(
        AppEdgeRequest request,
        string errorCode,
        string message,
        int status,
        string mode,
        string? routeOverride = null)
    {
        if (errorSink is null)
        {
            return;
        }

        errorSink.Capture(new ErrorCapture(
            Key: request.Key,
            Version: request.Release.Release.Version,
            Trigger: AppTrigger.Proxy,
            Type: string.IsNullOrEmpty(errorCode) ? "proxy_failed" : errorCode,
            Message: message,
            Source: ErrorSource.Auto,
            Level: ErrorLevel.Error,
            Method: request.Http.Request.Method,
            RoutePath: string.IsNullOrEmpty(routeOverride) ? request.Path : routeOverride,
            Status: status,
            ErrorCode: errorCode,
            TenantId: request.Tenant?.Id,
            UserId: request.User?.Id,
            RequestId: AppEdgeHeaders.EnsureRequestId(request.Http),
            TraceId: AppEdgeHeaders.ResolveTraceId(request.Http),
            Tags: new Dictionary<string, string>(1, StringComparer.Ordinal) { ["mode"] = mode },
            ErrorsEnabled: request.Manifest.Observability?.Errors ?? true));
    }

    private sealed class ProxyRunState(
        AppEdgeRequest request,
        ParsedProxyDirective parsed,
        HttpResponseMessage upstream,
        CancellationTokenSource upstreamCts,
        CancellationToken totalToken)
    {
        public AppEdgeRequest Request { get; } = request;
        public ParsedProxyDirective Parsed { get; } = parsed;
        public HttpResponseMessage Upstream { get; } = upstream;
        public CancellationTokenSource UpstreamCts { get; } = upstreamCts;
        public CancellationToken TotalToken { get; } = totalToken;
        public int Status { get; set; } = 200;
        public long ResponseBytes { get; set; }
        public long EventCount { get; set; }
        public string? ErrorCode { get; set; }
        public AppLogLevel LogLevel { get; set; } = AppLogLevel.Info;
    }
}
