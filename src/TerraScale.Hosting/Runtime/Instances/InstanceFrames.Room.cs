using System.Text.Json;

namespace TerraScale.Hosting;

public static partial class AppInstanceFrames
{
    public static string? ResolveRoom(AppInvocation invocation, byte[] requestFrame)
    {
        if (invocation.Manifest.EffectiveInstances.Key != AppInstanceKeyMode.Room
            || invocation.Trigger is not (AppTrigger.Socket or AppTrigger.Live)
            || AbiFrame.Read(requestFrame) is not AbiMessage message)
        {
            return null;
        }

        var meta = message.Meta;
        if (invocation.Trigger == AppTrigger.Live)
        {
            return meta.TryGetProperty("room", out var room) && room.ValueKind == JsonValueKind.String
                ? room.GetString()
                : null;
        }

        if (!meta.TryGetProperty("rooms", out var rooms) || rooms.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? first = null;
        foreach (var item in rooms.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name
                && (first is null || string.CompareOrdinal(name, first) < 0))
            {
                first = name;
            }
        }

        return first;
    }
}
