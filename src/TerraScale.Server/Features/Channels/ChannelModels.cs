using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Features.Channels;

public sealed record ChannelStats(string Name, int Subscribers, int Present, long Published)
{
    public long PresenceBytes { get; init; }
}

public sealed record ChannelListResponse(IReadOnlyList<ChannelStats> Channels);

public sealed record ProjectChannelEntry(
    string Database,
    string Name,
    int Subscribers,
    int Present,
    long Published,
    long PresenceBytes);

public sealed record ChannelsProjectResponse(
    string ProjectId,
    int Connections,
    int ActiveChannels,
    long Present,
    long PresenceBytes,
    long MessagesIn,
    long MessagesOut,
    long BytesIn,
    long BytesOut,
    long Errors,
    string PlanSlug,
    int MaxConnections,
    int MaxChannels,
    int MaxInboundPerSecond,
    int MaxOutboundPerSecond,
    bool RelayEnabled,
    bool RelayConnected,
    IReadOnlyList<ProjectChannelEntry> Channels);

public sealed record ChannelBroadcastRequest(
    [property: Description("Event name delivered to subscribers.")] string Event,
    [property: Description("Any JSON value delivered to subscribers.")] JsonElement? Data = null);

public sealed record ChannelBroadcastResponse(bool Published);

public sealed record ChannelPresenceMember(string Id, JsonElement Data);

public sealed record ChannelClientMessage(string? Op, string? Channel, string? Event, JsonElement? Data);

public sealed record ChannelServerFrame(
    string Op,
    string Channel,
    string? Event = null,
    JsonElement? Data = null,
    string? Code = null,
    string? Message = null,
    int? RetryAfterMs = null);

public sealed record ChannelRelayMessage(
    string Node,
    string Kind,
    string? Event = null,
    JsonElement? Data = null,
    string? Id = null,
    IReadOnlyList<ChannelPresenceMember>? Members = null,
    int? TtlSeconds = null);

public static class ChannelOps
{
    public const string Subscribe = "subscribe";
    public const string Unsubscribe = "unsubscribe";
    public const string Broadcast = "broadcast";
    public const string Track = "track";
    public const string Untrack = "untrack";
    public const string Subscribed = "subscribed";
    public const string Unsubscribed = "unsubscribed";
    public const string Presence = "presence";
    public const string Error = "error";
}

public static class ChannelRelayKinds
{
    public const string Broadcast = "broadcast";
    public const string Track = "track";
    public const string Untrack = "untrack";
    public const string State = "state";
    public const string Sync = "sync";
}

public sealed record ChannelScope(string ProjectId, string DatabaseId)
{
    private readonly string _subjectTokens = string.Concat(".", ChannelNames.SubjectToken(ProjectId), ".", ChannelNames.SubjectToken(DatabaseId), ".");

    public string Key { get; } = string.Concat(ProjectId, "\u001f", DatabaseId);

    public string Subject(string prefix, string channel) =>
        string.Concat(prefix, _subjectTokens, channel);
}

public static class ChannelNames
{
    public const int MaxLength = 96;

    public const int MaxEventLength = 96;

    public static bool IsValid(string? name)
    {
        if (name is not { Length: > 0 and <= MaxLength })
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or ':' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidEvent(string? name)
    {
        if (name is not { Length: > 0 and <= MaxEventLength })
        {
            return false;
        }

        foreach (var c in name)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }

    public static string SubjectToken(string value)
    {
        if (value.Length is > 0 and <= 64)
        {
            var safe = true;
            foreach (var c in value)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                {
                    safe = false;
                    break;
                }
            }

            if (safe)
            {
                return value;
            }
        }

        return "h" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)), 0, 16);
    }
}
