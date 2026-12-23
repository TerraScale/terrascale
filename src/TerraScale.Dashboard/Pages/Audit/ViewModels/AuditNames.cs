using TerraScale.Dashboard.Pages.Audit.Models;

namespace TerraScale.Dashboard.Pages.Audit.ViewModels;

public sealed class AuditNames
{
    private const string ApiKey = "api_key";
    private const string AppDomain = "app_domain";
    private const string Backup = "backup";
    private const string Invite = "invite";
    private const string Member = "member";
    private const string OAuthClient = "oauth_client";
    private const string Project = "project";
    private const string User = "user";
    private const string Webhook = "webhook";
    private const int LogPageSize = 200;

    private static readonly string[] NamedByLists = [ApiKey, OAuthClient, Webhook, Member];

    private readonly Dictionary<(string Type, string Id), string> _names = [];

    public static AuditNames From(IReadOnlyList<AuditLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var names = new AuditNames();
        names.Learn(entries);
        return names;
    }

    public static async ValueTask<AuditNames> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        IReadOnlyList<AuditLogEntry> entries,
        IReadOnlyCollection<ProjectMemberInfo> members,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(members);
        var names = From(entries);
        foreach (var member in members)
        {
            names._names[(Member, member.UserId)] = string.IsNullOrWhiteSpace(member.Name) ? member.Email : member.Name;
        }

        await Task.WhenAll(names.Missing(entries).Select(type => names.LearnListAsync(sdk, projectId, type, cancellationToken)));
        await Task.WhenAll(names.Missing(entries).Select(type => names.LearnLogAsync(sdk, projectId, type, cancellationToken)));
        return names;
    }

    public AuditTarget TargetOf(AuditLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Action == "member.joined")
        {
            return new AuditTarget(Detail(entry, "role") ?? "member", string.Empty, true);
        }

        var name = entry.TargetType switch
        {
            Backup => Detail(entry, "database"),
            _ => Recorded(entry) ?? _names.GetValueOrDefault((entry.TargetType, entry.TargetId)),
        };
        var label = entry.TargetType switch
        {
            Invite when name is not null && entry.Action == "member.invited" => string.Empty,
            Backup when name is not null => "a backup of",
            Invite when name is not null => "the invite for",
            _ => AuditRoutes.TargetTypeLabel(entry.TargetType),
        };
        return name is not null
            ? new AuditTarget(label, name, true)
            : new AuditTarget(label, entry.TargetId, !NamedByLists.Contains(entry.TargetType, StringComparer.Ordinal) && entry.TargetType is not (Backup or Invite));
    }

    public string ActorOf(AuditLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.ActorType switch
        {
            ApiKey when _names.TryGetValue((ApiKey, entry.ActorId), out var key) => $"API key {key}",
            User when _names.TryGetValue((Member, entry.ActorId), out var member) => member,
            _ => ActorLabelOf(entry),
        };
    }

    public static string ActorLabelOf(AuditLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.ActorType switch
        {
            ApiKey when IsKeyPrefix(entry.ActorLabel) || string.IsNullOrWhiteSpace(entry.ActorLabel) => "An API key",
            ApiKey => $"API key {entry.ActorLabel}",
            _ => string.IsNullOrWhiteSpace(entry.ActorLabel) ? entry.ActorId : entry.ActorLabel,
        };
    }

    private static bool IsKeyPrefix(string label) =>
        label.StartsWith("ts_", StringComparison.Ordinal) && label.EndsWith('…') && !label.Contains(' ', StringComparison.Ordinal);

    private static string? Detail(AuditLogEntry entry, string key) =>
        entry.Metadata is { } details && details.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string? Recorded(AuditLogEntry entry) => entry.TargetType switch
    {
        ApiKey or OAuthClient or Project => Detail(entry, "name"),
        Webhook => Detail(entry, "host"),
        Invite or Member => Detail(entry, "email"),
        AppDomain => Detail(entry, "host") is { } host ? host + (Detail(entry, "path") is { } path and not "/" ? path : string.Empty) : null,
        _ => null,
    };

    private void Learn(IReadOnlyList<AuditLogEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (Recorded(entry) is { } name)
            {
                _names.TryAdd((entry.TargetType, entry.TargetId), name);
            }
        }

        foreach (var entry in entries)
        {
            if (entry.ActorType == User && !string.IsNullOrWhiteSpace(entry.ActorLabel))
            {
                _names.TryAdd((Member, entry.ActorId), entry.ActorLabel);
            }
        }
    }

    private string[] Missing(IReadOnlyList<AuditLogEntry> entries)
    {
        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (NamedByLists.Contains(entry.TargetType, StringComparer.Ordinal)
                && Recorded(entry) is null
                && !_names.ContainsKey((entry.TargetType, entry.TargetId)))
            {
                missing.Add(entry.TargetType);
            }

            if (entry.ActorType == ApiKey && !_names.ContainsKey((ApiKey, entry.ActorId)))
            {
                missing.Add(ApiKey);
            }
        }

        return [.. missing];
    }

    private async Task LearnListAsync(TerraScaleClient sdk, string projectId, string type, CancellationToken cancellationToken)
    {
        switch (type)
        {
            case ApiKey:
                foreach (var key in await sdk.Projects.ListApiKeysAsync(projectId, cancellationToken) switch
                {
                    IReadOnlyList<ApiKeyInfo> keys => keys,
                    ApiFailure => [],
                })
                {
                    Add(ApiKey, key.Id, key.Name);
                }

                break;
            case OAuthClient:
                foreach (var client in await sdk.OAuthClients.ListOAuthClientsAsync(projectId, cancellationToken) switch
                {
                    IReadOnlyList<OAuthClientInfo> clients => clients,
                    ApiFailure => [],
                })
                {
                    Add(OAuthClient, client.ClientId, client.Name);
                }

                break;
            case Webhook:
                foreach (var hook in await sdk.Webhooks(projectId).ListAsync(cancellationToken) switch
                {
                    IReadOnlyList<WebhookInfo> hooks => hooks,
                    ApiFailure => [],
                })
                {
                    Add(Webhook, hook.Id, Uri.TryCreate(hook.Url, UriKind.Absolute, out var url) ? url.Host : null);
                }

                break;
            default:
                break;
        }
    }

    private async Task LearnLogAsync(TerraScaleClient sdk, string projectId, string type, CancellationToken cancellationToken)
    {
        var action = type == Member ? "member.joined" : $"{type}.created";
        var outcome = await sdk.Projects.ListAuditLogsAsync(projectId, new PageOptions(LogPageSize), action, cancellationToken);
        var recorded = outcome switch
        {
            ItemPage<AuditLogEntry> page => page.Items,
            ApiFailure => [],
        };
        foreach (var entry in recorded)
        {
            Add(entry.TargetType, entry.TargetId, Recorded(entry));
        }
    }

    private void Add(string type, string id, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        lock (_names)
        {
            _names.TryAdd((type, id), name);
        }
    }
}
