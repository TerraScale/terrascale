using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace TerraScale;

public sealed partial class AppsClient
{
    public async Task<AppLogsOutcome> GetLogsAsync(
        string projectId,
        string app,
        AppLogFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        if (filter?.Limit is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 1000);
        }

        var path = SdkPath.WithQuery(
            $"{AppPath(projectId, app)}/logs",
            ("limit", filter?.Limit?.ToString(CultureInfo.InvariantCulture)),
            ("cursor", filter?.Cursor),
            ("tenantId", filter?.TenantId),
            ("level", filter?.Level is { } level ? FormatLogLevel(level) : null),
            ("kind", filter?.Kind is { } kind ? FormatLogKind(kind) : null));

        var wire = await _transport.GetAsync<AppLogsWireResponse, AppLogsWireOutcome>(
            path,
            SdkWireJsonContext.Default.AppLogsWireResponse,
            static body => body,
            cancellationToken).ConfigureAwait(false);

        return MapLogsOutcome(wire);
    }

    public async IAsyncEnumerable<AppLogStreamEvent> StreamLogsAsync(
        string projectId,
        string app,
        AppLogFilter? filter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var path = SdkPath.WithQuery(
            $"{AppPath(projectId, app)}/logs/stream",
            ("tenantId", filter?.TenantId),
            ("level", filter?.Level is { } level ? FormatLogLevel(level) : null),
            ("kind", filter?.Kind is { } kind ? FormatLogKind(kind) : null));

        var opened = await _transport.SendStreamAsync<SseOpenOutcome>(
            HttpMethod.Get,
            path,
            CollectionClient.EventStreamMediaType,
            [],
            static (response, stream) => new SseConnection(response, stream),
            cancellationToken).ConfigureAwait(false);

        var (connection, openFailure) = SplitSse(opened);
        if (openFailure is { } fail)
        {
            yield return fail;
            yield break;
        }
        if (connection is null)
        {
            yield return (ApiFailure)new UnexpectedResponse(0, ApiErrorCodes.EmptyResponse, "Log stream did not open.");
            yield break;
        }

        await using (connection.ConfigureAwait(false))
        {
            using var reader = new ServerSentEventReader(connection.Stream);
            while (!cancellationToken.IsCancellationRequested)
            {
                var next = await reader.NextAsync(cancellationToken).ConfigureAwait(false);
                var (item, stop) = ParseLogSse(next);
                if (item is { } evt)
                {
                    yield return evt;
                }
                if (stop)
                {
                    yield break;
                }
            }
        }
    }

    private static (SseConnection? Connection, ApiFailure? Failure) SplitSse(SseOpenOutcome outcome) => outcome switch
    {
        SseConnection connection => (connection, null),
        ApiFailure failure => (null, failure),
    };

    private static (AppLogStreamEvent? Event, bool Stop) ParseLogSse(SseReadOutcome outcome) => outcome switch
    {
        ServerSentEvent sse => ParseLogEvent(sse),
        SseStreamEnded => (null, true),
        SseEventTooLarge tooLarge => ((ApiFailure)new TransportFailure($"Log stream event exceeded {tooLarge.LimitBytes} bytes.") { Code = ApiErrorCodes.EventTooLarge }, true),
        TransportFailure failure => ((ApiFailure)failure, true),
    };

    private static (AppLogStreamEvent? Event, bool Stop) ParseLogEvent(ServerSentEvent sse)
    {
        try
        {
            switch (sse.EventType)
            {
                case "servers":
                    var servers = JsonSerializer.Deserialize(sse.DataUtf8.Span, SdkWireJsonContext.Default.AppLogServersEvent);
                    return servers is not null
                        ? (servers, false)
                        : ((ApiFailure)new UnexpectedResponse(200, ApiErrorCodes.InvalidJson, "Invalid servers event in log stream."), true);
                case "log":
                    var wire = JsonSerializer.Deserialize(sse.DataUtf8.Span, SdkWireJsonContext.Default.AppLogItemWire);
                    if (wire is null)
                    {
                        return ((ApiFailure)new UnexpectedResponse(200, ApiErrorCodes.InvalidJson, "Invalid log event in log stream."), true);
                    }
                    var (mapped, error) = MapLogItem(wire);
                    return mapped is { } logItem ? (logItem, false) : (error ?? (ApiFailure)new UnexpectedResponse(200, ApiErrorCodes.InvalidJson, "Invalid log event."), true);
                case "gap":
                    var gap = JsonSerializer.Deserialize(sse.DataUtf8.Span, SdkWireJsonContext.Default.AppLogGapEvent);
                    return gap is not null
                        ? (gap, false)
                        : ((ApiFailure)new UnexpectedResponse(200, ApiErrorCodes.InvalidJson, "Invalid gap event in log stream."), true);
                default:
                    return (null, false);
            }
        }
        catch (JsonException ex)
        {
            return ((ApiFailure)new UnexpectedResponse(200, ApiErrorCodes.InvalidJson, ex.Message), true);
        }
    }

    private static AppLogsOutcome MapLogsOutcome(AppLogsWireOutcome outcome) => outcome switch
    {
        AppLogsWireResponse response => MapLogsResponse(response),
        ApiFailure failure => failure,
    };

    private static AppLogsOutcome MapLogsResponse(AppLogsWireResponse response)
    {
        var items = new AppLogItem[response.Items.Count];
        for (var i = 0; i < response.Items.Count; i++)
        {
            var (mapped, error) = MapLogItem(response.Items[i]);
            if (error is { } err)
            {
                return err;
            }
            if (mapped is not { } logItem)
            {
                return (ApiFailure)new UnexpectedResponse(200, ApiErrorCodes.InvalidJson, "Invalid log item.");
            }
            items[i] = logItem;
        }

        return new AppLogsResponse(
            items,
            response.NextCursor,
            response.HasMore,
            response.Gap,
            response.Missed,
            response.Servers,
            response.UnavailableServers);
    }

    private static (AppLogItem? Item, ApiFailure? Error) MapLogItem(AppLogItemWire wire) => wire.Kind switch
    {
        "request" => (new AppRequestLogEntry(
            wire.Node ?? string.Empty,
            wire.Sequence,
            wire.At,
            wire.Version ?? string.Empty,
            wire.Method ?? string.Empty,
            wire.Path ?? string.Empty,
            wire.Status ?? 0,
            wire.DurationMs ?? 0,
            wire.Trigger ?? string.Empty,
            wire.ErrorCode, wire.TenantId), null),
        "guest" => (new AppGuestLogEntry(
            wire.Node ?? string.Empty,
            wire.Sequence,
            wire.At,
            wire.Version ?? string.Empty,
            wire.Level ?? string.Empty,
            wire.Message ?? string.Empty,
            wire.Fields,
            wire.InvocationId ?? string.Empty, wire.TenantId), null),
        _ => (null, new UnexpectedResponse(200, ApiErrorCodes.InvalidJson, $"Unknown app log item kind '{wire.Kind}'.")),
    };

    private static string FormatLogLevel(AppLogLevel level) => level switch
    {
        AppLogLevel.Debug => "debug",
        AppLogLevel.Info => "info",
        AppLogLevel.Warn => "warn",
        AppLogLevel.Error => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(level)),
    };

    private static string FormatLogKind(AppLogKind kind) => kind switch
    {
        AppLogKind.Request => "request",
        AppLogKind.Guest => "guest",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
