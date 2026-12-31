using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Rooms;

public sealed record AppRoomList(string ProjectId, string App, IReadOnlyList<string> Rooms);

public sealed record RoomInterestUpdate(
    string BootId,
    long Sequence,
    bool Snapshot,
    int Part,
    int Parts,
    IReadOnlyList<AppRoomList>? Join,
    IReadOnlyList<AppRoomList>? Leave);

public sealed record RoomRelayMessage(
    string ProjectId,
    string App,
    string Room,
    string Event,
    JsonElement? Data,
    byte[]? Body,
    bool Binary,
    int Hop);

public sealed record RoomRelayRequest(
    string OriginNode,
    RoomInterestUpdate? Interest,
    IReadOnlyList<RoomRelayMessage>? Messages);

public sealed record RoomRelayResponse(
    string Delivered,
    int AcceptedMessages,
    int IgnoredUnknownApp,
    bool InterestApplied);

public readonly record struct RoomBodyBytes(byte[] Data);
public readonly record struct RoomBodyTooLarge;
public readonly union RoomBodyReadOutcome(RoomBodyBytes, RoomBodyTooLarge);

internal static class RoomWireValidation
{
    public static async ValueTask<RoomBodyReadOutcome> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[Math.Min(16_384, maxBytes + 1)];
        var total = 0;
        while (true)
        {
            var remaining = maxBytes + 1 - total;
            var toRead = Math.Min(chunk.Length, remaining);
            var read = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return new RoomBodyBytes(buffer.ToArray());
            }

            total += read;
            if (total > maxBytes)
            {
                return new RoomBodyTooLarge();
            }

            buffer.Write(chunk, 0, read);
        }
    }

    public static string? ValidateRequest(RoomRelayRequest? request, RoomOptions options)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.OriginNode) || request.OriginNode.Length > 256)
        {
            return "A valid originNode is required.";
        }

        if (request.Messages is { Count: > 0 } messages && messages.Count > options.MaxInboundMessages)
        {
            return "Too many messages in batch.";
        }

        if (request.Interest is { } interest)
        {
            if (string.IsNullOrWhiteSpace(interest.BootId) || interest.BootId.Length > 64)
            {
                return "A valid interest bootId is required.";
            }

            if (interest.Sequence < 0 || interest.Parts < 1 || interest.Parts > 1_000 || interest.Part < 0 || interest.Part >= interest.Parts)
            {
                return "Invalid interest sequence or part range.";
            }

            var totalRooms = 0;
            if (ValidateAppRoomLists(interest.Join, options.MaxInboundInterestRooms, ref totalRooms) is { } joinError)
            {
                return joinError;
            }

            if (ValidateAppRoomLists(interest.Leave, options.MaxInboundInterestRooms, ref totalRooms) is { } leaveError)
            {
                return leaveError;
            }
        }

        return null;
    }

    private static string? ValidateAppRoomLists(IReadOnlyList<AppRoomList>? lists, int limit, ref int totalRooms)
    {
        if (lists is null)
        {
            return null;
        }

        for (var i = 0; i < lists.Count; i++)
        {
            var entry = lists[i];
            if (entry is null || entry.Rooms is null)
            {
                return "Interest entries must include a room list.";
            }

            totalRooms += entry.Rooms.Count;
            if (totalRooms > limit)
            {
                return "Too many interest rooms in batch.";
            }

            if (string.IsNullOrEmpty(entry.ProjectId) || string.IsNullOrEmpty(entry.App))
            {
                return "Interest entries must specify projectId and app.";
            }
        }

        return null;
    }

    internal static string WireName(AppKey key) => key.Preview is { } scope
        ? $"{key.Name}/{scope.Id}/{scope.Secrets}"
        : key.Name;

    internal static AppKey WireKey(string projectId, string app)
    {
        var parts = app.Split('/');
        return parts.Length == 4 && parts[1].Length is > 0 and <= 64 && long.TryParse(parts[2], out _)
            && parts[3] is "preview" or "fallback" or "production"
            ? new AppKey(projectId, parts[0]) { Preview = new AppPreviewScope($"{parts[1]}/{parts[2]}", parts[3]) }
            : new AppKey(projectId, app);
    }

    public static IReadOnlyList<AppRoomList> GroupTopics(IReadOnlyList<RoomTopic> topics)
    {
        if (topics.Count == 0)
        {
            return [];
        }

        var map = new Dictionary<AppKey, List<string>>();
        for (var i = 0; i < topics.Count; i++)
        {
            var topic = topics[i];
            if (!map.TryGetValue(topic.Key, out var rooms))
            {
                rooms = [];
                map[topic.Key] = rooms;
            }

            rooms.Add(topic.Room);
        }

        var result = new List<AppRoomList>(map.Count);
        foreach (var (key, rooms) in map)
        {
            result.Add(new AppRoomList(key.ProjectId, WireName(key), rooms));
        }

        return result;
    }

    public static IReadOnlyList<IReadOnlyList<AppRoomList>> ChunkTopics(IReadOnlyList<RoomTopic> topics, int maxRoomsPerChunk)
    {
        if (topics.Count == 0)
        {
            return [[]];
        }

        var chunks = new List<IReadOnlyList<AppRoomList>>();
        var current = new List<RoomTopic>(Math.Min(topics.Count, maxRoomsPerChunk));
        for (var i = 0; i < topics.Count; i++)
        {
            current.Add(topics[i]);
            if (current.Count >= maxRoomsPerChunk)
            {
                chunks.Add(GroupTopics(current));
                current.Clear();
            }
        }

        if (current.Count > 0)
        {
            chunks.Add(GroupTopics(current));
        }

        return chunks;
    }
}
