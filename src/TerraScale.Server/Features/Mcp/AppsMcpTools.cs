using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Mcp;

internal sealed class AppsMcpTools(AppsMcpDispatch dispatch)
{
    private const string AppsRoute = "/projects/{projectId}/apps";
    private const string AppRoute = AppsRoute + "/{app}";
    private const string RoutesRoute = AppRoute + "/routes";
    private const string TriggersRoute = AppRoute + "/triggers";
    private const string LogsRoute = AppRoute + "/logs";
    private const string MetricsRoute = AppRoute + "/metrics";
    private const string RollbackRoute = AppRoute + "/rollback";
    private const string SecretsRoute = AppRoute + "/secrets";
    private const string PreviewsRoute = AppRoute + "/previews";
    private const string PromoteRoute = AppRoute + "/previews/{version}/promote";
    private const int DefaultLogLimit = 50;
    private const int MaxLogLimit = 1000;
    private const int MaxDescribeReleases = 20;

    public async Task<McpResult> CallAsync(HttpContext context, string name, JsonElement args)
    {
        if (!AppsMcpDefinitions.Valid(name, args))
        {
            return new McpInvalid("Unknown app tool or invalid arguments. Check tools/list for the input schema.");
        }

        var requireApp = name != "apps_list";
        return await dispatch.ResolveTargetAsync(context, args, requireApp, context.RequestAborted) switch
        {
            AppsMcpTarget target => name switch
            {
                "apps_list" => await ListAsync(context, target),
                "apps_describe" => await DescribeAsync(context, target, args),
                "apps_logs" => await LogsAsync(context, target, args),
                "apps_metrics" => await MetricsAsync(context, target, args),
                "apps_preview_create" => await CreatePreviewAsync(context, target, args),
                "apps_promote" => await PromoteAsync(context, target, args),
                "apps_rollback" => await RollbackAsync(context, target, args),
                "apps_secrets_list" => await ListSecretsAsync(context, target),
                _ => new McpInvalid("Unknown app tool."),
            },
            McpFailure failure => failure,
            McpInvalid invalid => invalid,
        };
    }

    private async Task<McpResult> ListAsync(HttpContext context, AppsMcpTarget target)
    {
        var response = await dispatch.SendAsync(
            context,
            "GET",
            AppsRoute,
            new { path = new { projectId = target.ProjectId } },
            target.KeyProject);
        if (response is null)
        {
            return AppsMcpDispatch.Unavailable("App hosting");
        }

        if (!response.Ok)
        {
            return new McpFailure(response);
        }

        var items = new List<object>();
        var rawItems = response.Data.Field("items");
        if (rawItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rawItems.EnumerateArray())
            {
                var releases = item.Field("releases");
                items.Add(new
                {
                    name = item.Text("name"),
                    url = item.Text("url"),
                    version = item.Text("version"),
                    updatedAt = item.Text("updatedAt"),
                    needsRedeploy = item.Field("needsRedeploy").ValueKind == JsonValueKind.True,
                    releaseCount = releases.ValueKind == JsonValueKind.Array ? releases.GetArrayLength() : 0,
                });
            }
        }

        return new McpSuccess(new
        {
            projectId = target.ProjectId,
            total = items.Count,
            items,
        });
    }

    private async Task<McpResult> DescribeAsync(HttpContext context, AppsMcpTarget target, JsonElement args)
    {
        var includeReleases = args.Field("include_releases").ValueKind != JsonValueKind.False;
        var pathArgs = new { path = new { projectId = target.ProjectId, app = target.App! } };
        var appResponse = await dispatch.SendAsync(context, "GET", AppRoute, pathArgs, target.KeyProject);
        if (appResponse is null)
        {
            return AppsMcpDispatch.Unavailable("App hosting");
        }

        if (!appResponse.Ok)
        {
            return new McpFailure(appResponse);
        }

        var routesResponse = await dispatch.SendAsync(context, "GET", RoutesRoute, pathArgs, target.KeyProject);
        if (routesResponse is not null && !routesResponse.Ok && IsAuthOrMissing(routesResponse))
        {
            return new McpFailure(routesResponse);
        }

        var triggersResponse = await dispatch.SendAsync(context, "GET", TriggersRoute, pathArgs, target.KeyProject);
        if (triggersResponse is not null && !triggersResponse.Ok && IsAuthOrMissing(triggersResponse))
        {
            return new McpFailure(triggersResponse);
        }

        var data = appResponse.Data;
        var activeVersion = data.Text("version");
        JsonElement activeManifest = default;
        var releases = new List<object>();
        var rawReleases = data.Field("releases");
        if (rawReleases.ValueKind == JsonValueKind.Array)
        {
            foreach (var rel in rawReleases.EnumerateArray())
            {
                var relVersion = rel.Text("version");
                if (activeManifest.ValueKind == JsonValueKind.Undefined && string.Equals(relVersion, activeVersion, StringComparison.Ordinal))
                {
                    activeManifest = rel.Field("manifest");
                }

                if (includeReleases && releases.Count < MaxDescribeReleases)
                {
                    releases.Add(new
                    {
                        version = relVersion,
                        createdAt = rel.Text("createdAt"),
                        moduleSha256 = rel.Text("moduleSha256"),
                        moduleBytes = rel.Field("moduleBytes").ValueKind == JsonValueKind.Number ? rel.Field("moduleBytes").GetInt64() : 0,
                        assetCount = rel.Field("assetCount").ValueKind == JsonValueKind.Number ? rel.Field("assetCount").GetInt32() : 0,
                        assetBytes = rel.Field("assetBytes").ValueKind == JsonValueKind.Number ? rel.Field("assetBytes").GetInt64() : 0,
                        needsRedeploy = rel.Field("needsRedeploy").ValueKind == JsonValueKind.True,
                    });
                }
            }
        }

        object? triggers = null;
        if (triggersResponse is { Ok: true })
        {
            triggers = SanitizeTriggers(triggersResponse.Data);
        }

        return new McpSuccess(new
        {
            projectId = target.ProjectId,
            name = data.Text("name"),
            url = data.Text("url"),
            version = activeVersion,
            updatedAt = data.Text("updatedAt"),
            needsRedeploy = data.Field("needsRedeploy").ValueKind == JsonValueKind.True,
            manifest = activeManifest.ValueKind == JsonValueKind.Undefined ? (object?)null : activeManifest.Clone(),
            routes = routesResponse is { Ok: true } ? routesResponse.Data.Clone() : (object?)null,
            routesUnavailable = routesResponse is null || !routesResponse.Ok,
            triggers,
            triggersUnavailable = triggersResponse is null || !triggersResponse.Ok,
            releases = includeReleases ? releases : null,
            untrustedFieldsNote = AppsMcpUntrusted.OutputNotice,
        });
    }

    private async Task<McpResult> LogsAsync(HttpContext context, AppsMcpTarget target, JsonElement args)
    {
        var requestedLimit = DefaultLogLimit;
        var limitField = args.Field("limit");
        if (limitField.ValueKind == JsonValueKind.Number)
        {
            if (!limitField.TryGetInt32(out requestedLimit) || requestedLimit < 1 || requestedLimit > MaxLogLimit)
            {
                return new McpInvalid($"limit must be an integer between 1 and {MaxLogLimit}.");
            }
        }

        var cursor = args.Text("cursor");
        var level = args.Text("level");
        var kind = args.Text("kind");
        if (level is not (null or "debug" or "info" or "warn" or "error"))
        {
            return new McpInvalid("level must be debug, info, warn, or error.");
        }

        if (kind is not (null or "request" or "guest"))
        {
            return new McpInvalid("kind must be request or guest.");
        }

        var effectiveLimit = requestedLimit;
        McpResponse? response = null;
        var retriedForSize = false;
        while (true)
        {
            var query = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["limit"] = effectiveLimit,
            };
            if (!string.IsNullOrEmpty(cursor))
            {
                query["cursor"] = cursor;
            }
            if (level is not null)
            {
                query["level"] = level;
            }
            if (kind is not null)
            {
                query["kind"] = kind;
            }

            response = await dispatch.SendAsync(
                context,
                "GET",
                LogsRoute,
                new { path = new { projectId = target.ProjectId, app = target.App! }, query },
                target.KeyProject);
            if (response is null)
            {
                return AppsMcpDispatch.Unavailable("App hosting");
            }

            if (response.Ok)
            {
                break;
            }

            if (IsOverflow(response) && effectiveLimit > 1)
            {
                effectiveLimit = Math.Max(1, effectiveLimit / 2);
                retriedForSize = true;
                continue;
            }

            return new McpFailure(response);
        }

        var rawData = response.Data;
        var (items, trimmed, itemTruncated, omitted) = AppsMcpUntrusted.TrimLogItems(rawData.Field("items"));
        var hasMore = rawData.Field("hasMore").ValueKind == JsonValueKind.True || trimmed || retriedForSize;
        var nextCursor = trimmed ? null : rawData.Text("nextCursor");
        var servers = ReadStringList(rawData.Field("servers"));
        var unavailable = ReadUnavailableServers(rawData.Field("unavailableServers"));
        var gap = rawData.Field("gap").ValueKind == JsonValueKind.True;
        var missed = rawData.Field("missed").ValueKind == JsonValueKind.Number ? rawData.Field("missed").GetInt64() : 0;

        string? truncationNote = null;
        if (trimmed || retriedForSize || itemTruncated)
        {
            truncationNote = trimmed
                ? $"Output capped at {AppsMcpUntrusted.MaxLogPayloadBytes} bytes; {omitted} entries from this page were omitted. Retry with a smaller limit or narrower level/kind filter to read further."
                : retriedForSize
                    ? $"Page limit was automatically reduced from {requestedLimit} to {effectiveLimit} to stay within the MCP output limit."
                    : "One or more oversized log fields or messages were truncated.";
        }

        return new McpSuccess(new
        {
            projectId = target.ProjectId,
            app = target.App,
            returned = items.Count,
            requestedLimit,
            effectiveLimit,
            truncated = trimmed || retriedForSize || itemTruncated,
            itemTruncated,
            omitted,
            truncationNote,
            hasMore,
            nextCursor,
            gap,
            missed,
            servers,
            unavailableServers = unavailable,
            logs = AppsMcpUntrusted.Wrap("app_logs", AppsMcpUntrusted.LogNotice, new { entries = items }),
        });
    }

    private async Task<McpResult> MetricsAsync(HttpContext context, AppsMcpTarget target, JsonElement args)
    {
        var range = args.Text("range") ?? "1h";
        if (range is not ("1h" or "6h" or "24h" or "7d" or "30d" or "90d"))
        {
            return new McpInvalid("range must be 1h, 6h, 24h, 7d, 30d, or 90d.");
        }

        var release = args.Text("release");
        if (release is not null && !AppOrigins.IsValidVersion(release))
        {
            return new McpInvalid("release must be a lowercase 64-character SHA-256 hex digest.");
        }

        var query = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["range"] = range,
        };
        if (release is not null)
        {
            query["release"] = release;
        }

        var response = await dispatch.SendAsync(
            context,
            "GET",
            MetricsRoute,
            new { path = new { projectId = target.ProjectId, app = target.App! }, query },
            target.KeyProject);
        if (response is null)
        {
            return AppsMcpDispatch.Unavailable("App metrics");
        }

        return response.Ok ? new McpSuccess(response.Data.Clone()) : new McpFailure(response);
    }

    private async Task<McpResult> CreatePreviewAsync(HttpContext context, AppsMcpTarget target, JsonElement args)
    {
        var module = args.Text("module");
        if (!AppOrigins.IsValidVersion(module))
        {
            return new McpInvalid("module must be a lowercase 64-character SHA-256 hex digest of a blob already uploaded by the CLI.");
        }

        var manifest = args.Field("manifest");
        if (manifest.ValueKind != JsonValueKind.Object)
        {
            return new McpInvalid("manifest must be a JSON object.");
        }

        var assets = args.Field("assets");
        if (assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object
                    || string.IsNullOrEmpty(asset.Text("path"))
                    || !AppOrigins.IsValidVersion(asset.Text("sha256"))
                    || string.IsNullOrEmpty(asset.Text("contentType"))
                    || asset.Field("bytes").ValueKind != JsonValueKind.Number
                    || !asset.Field("bytes").TryGetInt64(out var size)
                    || size < 0)
                {
                    return new McpInvalid("Each asset needs path, lowercase sha256, contentType, and non-negative integer bytes.");
                }
            }
        }

        var databaseOverrides = args.Field("database_overrides");
        if (databaseOverrides.ValueKind == JsonValueKind.Object && !AllStringValues(databaseOverrides))
        {
            return new McpInvalid("database_overrides must map binding names to database name strings.");
        }

        var bucketOverrides = args.Field("bucket_overrides");
        if (bucketOverrides.ValueKind == JsonValueKind.Object && !AllStringValues(bucketOverrides))
        {
            return new McpInvalid("bucket_overrides must map binding names to bucket name strings.");
        }

        var expectedVersion = args.Text("expected_version");
        if (expectedVersion is not null && !AppOrigins.IsValidVersion(expectedVersion))
        {
            return new McpInvalid("expected_version must be a lowercase 64-character SHA-256 hex digest.");
        }

        if (AppsMcpDispatch.RequireConfirmation(
            args,
            "apps_preview_create",
            target,
            new
            {
                module,
                assetCount = assets.ValueKind == JsonValueKind.Array ? assets.GetArrayLength() : 0,
                hasDatabaseOverrides = databaseOverrides.ValueKind == JsonValueKind.Object,
                hasBucketOverrides = bucketOverrides.ValueKind == JsonValueKind.Object,
                expectedVersion,
            }) is { } refusal)
        {
            return refusal;
        }

        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["manifest"] = manifest.Clone(),
            ["module"] = module,
        };
        if (assets.ValueKind == JsonValueKind.Array)
        {
            body["assets"] = assets.Clone();
        }
        if (databaseOverrides.ValueKind == JsonValueKind.Object)
        {
            body["databaseOverrides"] = databaseOverrides.Clone();
        }
        if (bucketOverrides.ValueKind == JsonValueKind.Object)
        {
            body["bucketOverrides"] = bucketOverrides.Clone();
        }
        if (expectedVersion is not null)
        {
            body["expectedVersion"] = expectedVersion;
        }

        var response = await dispatch.SendAsync(
            context,
            "POST",
            PreviewsRoute,
            new { path = new { projectId = target.ProjectId, app = target.App! }, body },
            target.KeyProject);
        if (response is null)
        {
            return AppsMcpDispatch.Unavailable("App previews");
        }

        return response.Ok ? new McpSuccess(response.Data.Clone()) : new McpFailure(response);
    }

    private async Task<McpResult> PromoteAsync(HttpContext context, AppsMcpTarget target, JsonElement args)
    {
        var version = args.Text("version");
        if (!IsPreviewVersion(version))
        {
            return new McpInvalid("version must be a lowercase 64-character SHA-256 hex digest or 8-character lowercase hex shortVersion.");
        }

        var expected = args.Text("expected_version");
        if (expected is not null && !AppOrigins.IsValidVersion(expected))
        {
            return new McpInvalid("expected_version must be a lowercase 64-character SHA-256 hex digest.");
        }

        var autoRollback = args.Field("auto_rollback");
        if (AppsMcpDispatch.RequireConfirmation(
            args,
            "apps_promote",
            target,
            new
            {
                version,
                expectedVersion = expected,
                hasAutoRollback = autoRollback.ValueKind == JsonValueKind.Object,
            }) is { } refusal)
        {
            return refusal;
        }

        var body = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (expected is not null)
        {
            body["expectedVersion"] = expected;
        }
        if (autoRollback.ValueKind == JsonValueKind.Object)
        {
            body["autoRollback"] = autoRollback.Clone();
        }

        var response = await dispatch.SendAsync(
            context,
            "POST",
            PromoteRoute,
            new { path = new { projectId = target.ProjectId, app = target.App!, version = version! }, body },
            target.KeyProject);
        if (response is null)
        {
            return AppsMcpDispatch.Unavailable("App previews");
        }

        return response.Ok ? new McpSuccess(response.Data.Clone()) : new McpFailure(response);
    }

    private async Task<McpResult> RollbackAsync(HttpContext context, AppsMcpTarget target, JsonElement args)
    {
        var version = args.Text("version");
        if (version is not null && !AppOrigins.IsValidVersion(version))
        {
            return new McpInvalid("version must be a lowercase 64-character SHA-256 hex digest.");
        }

        var expected = args.Text("expected_version");
        if (expected is not null && !AppOrigins.IsValidVersion(expected))
        {
            return new McpInvalid("expected_version must be a lowercase 64-character SHA-256 hex digest.");
        }

        if (AppsMcpDispatch.RequireConfirmation(
            args,
            "apps_rollback",
            target,
            new { version = version ?? "<previous release>", expectedVersion = expected }) is { } refusal)
        {
            return refusal;
        }

        var response = await dispatch.SendAsync(
            context,
            "POST",
            RollbackRoute,
            new
            {
                path = new { projectId = target.ProjectId, app = target.App! },
                body = new { version, expectedVersion = expected },
            },
            target.KeyProject);
        if (response is null)
        {
            return AppsMcpDispatch.Unavailable("App hosting");
        }

        if (!response.Ok)
        {
            return new McpFailure(response);
        }

        var data = response.Data;
        var releases = data.Field("releases");
        return new McpSuccess(new
        {
            projectId = target.ProjectId,
            name = data.Text("name"),
            url = data.Text("url"),
            version = data.Text("version"),
            updatedAt = data.Text("updatedAt"),
            needsRedeploy = data.Field("needsRedeploy").ValueKind == JsonValueKind.True,
            releaseCount = releases.ValueKind == JsonValueKind.Array ? releases.GetArrayLength() : 0,
        });
    }

    private async Task<McpResult> ListSecretsAsync(HttpContext context, AppsMcpTarget target)
    {
        var response = await dispatch.SendAsync(
            context,
            "GET",
            SecretsRoute,
            new { path = new { projectId = target.ProjectId, app = target.App! } },
            target.KeyProject);
        if (response is null)
        {
            return AppsMcpDispatch.Unavailable("App secrets");
        }

        if (!response.Ok)
        {
            return new McpFailure(response);
        }

        var items = new List<object>();
        var rawItems = response.Data.Field("items");
        if (rawItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rawItems.EnumerateArray())
            {
                items.Add(new
                {
                    name = item.Text("name"),
                    kind = item.Text("kind"),
                    version = item.Field("version").ValueKind == JsonValueKind.Number ? item.Field("version").GetInt64() : 0,
                    byteLength = item.Field("byteLength").ValueKind == JsonValueKind.Number ? item.Field("byteLength").GetInt32() : 0,
                    certificateNotAfter = item.Text("certificateNotAfter"),
                    updatedAt = item.Text("updatedAt"),
                    updatedBy = item.Text("updatedBy"),
                });
            }
        }

        return new McpSuccess(new
        {
            projectId = target.ProjectId,
            app = target.App,
            total = items.Count,
            items,
            note = AppsMcpDefinitions.SecretsCliHint,
        });
    }

    private static bool IsPreviewVersion(string? value)
    {
        if (AppOrigins.IsValidVersion(value))
        {
            return true;
        }

        if (value is not { Length: 8 })
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiHexDigitLower(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AllStringValues(JsonElement obj)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsOverflow(McpResponse response) =>
        !response.Ok
        && response.Data.Text("message") is { } message
        && message.StartsWith("Response exceeds 256 KiB", StringComparison.Ordinal);

    private static bool IsAuthOrMissing(McpResponse response) =>
        response.Data.Text("code") is "unauthorized" or "forbidden" or "project_mismatch" or "insufficient_scope"
            or "invalid_api_key" or "invalid_token" or "missing_token" or "platform_owner_only"
            or "project_not_found" or "app_not_found";

    private static object SanitizeTriggers(JsonElement triggers)
    {
        var crons = new List<object>();
        var rawCrons = triggers.Field("crons");
        if (rawCrons.ValueKind == JsonValueKind.Array)
        {
            foreach (var cron in rawCrons.EnumerateArray())
            {
                var lastRun = cron.Field("lastRun");
                object? sanitizedLastRun = null;
                if (lastRun.ValueKind == JsonValueKind.Object)
                {
                    var lastError = lastRun.Text("lastError");
                    sanitizedLastRun = new
                    {
                        id = lastRun.Text("id"),
                        slotAt = lastRun.Text("slotAt"),
                        state = lastRun.Text("state"),
                        attempts = lastRun.Field("attempts").ValueKind == JsonValueKind.Number ? lastRun.Field("attempts").GetInt32() : 0,
                        finishedAt = lastRun.Text("finishedAt"),
                        lastError = lastError is null
                            ? null
                            : AppsMcpUntrusted.Wrap("cron_last_error", AppsMcpUntrusted.OutputNotice, AppsMcpUntrusted.TruncateUtf8(AppsMcpUntrusted.StripUnsafeControlChars(lastError), AppsMcpUntrusted.MaxSingleStringBytes)),
                    };
                }

                crons.Add(new
                {
                    name = cron.Text("name"),
                    schedule = cron.Text("schedule"),
                    timezone = cron.Text("timezone"),
                    export = cron.Text("export"),
                    lastRun = sanitizedLastRun,
                    nextRunAt = cron.Text("nextRunAt"),
                });
            }
        }

        return new
        {
            version = triggers.Text("version"),
            crons,
            queues = triggers.Field("queues").ValueKind == JsonValueKind.Array ? triggers.Field("queues").Clone() : JsonElement.Parse("[]"),
        };
    }

    private static List<string> ReadStringList(JsonElement value)
    {
        var list = new List<string>();
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    list.Add(item.GetString()!);
                }
            }
        }

        return list;
    }

    private static List<object> ReadUnavailableServers(JsonElement value)
    {
        var list = new List<object>();
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                var reason = item.Text("reason");
                list.Add(new
                {
                    node = item.Text("node"),
                    region = item.Text("region"),
                    reason = reason is null ? null : AppsMcpUntrusted.TruncateUtf8(AppsMcpUntrusted.StripUnsafeControlChars(reason), 256),
                });
            }
        }

        return list;
    }
}
