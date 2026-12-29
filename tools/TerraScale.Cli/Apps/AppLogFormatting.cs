using System.Globalization;
using System.Text.Json;
using TerraScale;

namespace TerraScale.Cli.Apps;

internal static class AppLogFormatting
{
    internal static string FormatItem(AppLogItem item) => item switch
    {
        AppRequestLogEntry req => FormatRequest(req),
        AppGuestLogEntry guest => FormatGuest(guest),
    };

    private static string FormatRequest(AppRequestLogEntry req)
    {
        var time = AppAnsi.Dim(req.At.LocalDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture));
        var statusText = req.Status.ToString(CultureInfo.InvariantCulture);
        var coloredStatus = req.Status switch
        {
            >= 500 => AppAnsi.Red(statusText),
            >= 400 => AppAnsi.Yellow(statusText),
            >= 200 and < 300 => AppAnsi.Green(statusText),
            _ => statusText,
        };
        var duration = AppAnsi.Dim(AppCliOutput.FormatDuration(TimeSpan.FromMilliseconds(req.DurationMs)));
        var err = string.IsNullOrEmpty(req.ErrorCode) ? "" : "  " + AppAnsi.Red(req.ErrorCode);
        var node = string.IsNullOrEmpty(req.Node) ? "" : AppAnsi.Dim($"[{req.Node}] ");
        return $"{time} {node}{(req.TenantId is null ? "" : $"[{req.TenantId}] ")}{req.Method,-4} {req.Path}  {coloredStatus}  {duration}  {AppAnsi.Dim(req.Trigger)}{err}";
    }

    private static string FormatGuest(AppGuestLogEntry guest)
    {
        var time = AppAnsi.Dim(guest.At.LocalDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture));
        var levelUpper = guest.Level.ToUpperInvariant();
        var coloredLevel = guest.Level.ToLowerInvariant() switch
        {
            "error" => AppAnsi.Red(levelUpper),
            "warn" => AppAnsi.Yellow(levelUpper),
            "debug" => AppAnsi.Dim(levelUpper),
            _ => AppAnsi.Cyan(levelUpper),
        };
        var node = string.IsNullOrEmpty(guest.Node) ? "" : AppAnsi.Dim($"[{guest.Node}] ");
        var fields = guest.Fields is { Count: > 0 }
            ? "  " + AppAnsi.Dim(string.Join(' ', guest.Fields.Select(static kv => $"{kv.Key}={kv.Value}")))
            : "";
        return $"{time} {node}{(guest.TenantId is null ? "" : $"[{guest.TenantId}] ")}{coloredLevel,-5} {guest.Message}{fields}";
    }

    internal static void WriteJsonItem(AppLogItem item)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize<object>(item switch
        {
            AppRequestLogEntry req => new
            {
                kind = "request",
                req.Node,
                req.TenantId,
                req.Sequence,
                req.At,
                req.Version,
                req.Method,
                req.Path,
                req.Status,
                req.DurationMs,
                req.Trigger,
                req.ErrorCode,
            },
            AppGuestLogEntry guest => new
            {
                kind = "guest",
                guest.Node,
                guest.TenantId,
                guest.Sequence,
                guest.At,
                guest.Version,
                guest.Level,
                guest.Message,
                guest.Fields,
                guest.InvocationId,
            },
        }, Program.CompactJson));
    }

    internal static bool TryParseLevel(string? raw, out AppLogLevel? level)
    {
        level = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "debug":
                level = AppLogLevel.Debug;
                return true;
            case "info":
                level = AppLogLevel.Info;
                return true;
            case "warn" or "warning":
                level = AppLogLevel.Warn;
                return true;
            case "error":
                level = AppLogLevel.Error;
                return true;
            default:
                return false;
        }
    }

    internal static bool TryParseKind(string? raw, out AppLogKind? kind)
    {
        kind = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "request":
                kind = AppLogKind.Request;
                return true;
            case "guest":
                kind = AppLogKind.Guest;
                return true;
            default:
                return false;
        }
    }
}
