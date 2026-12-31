using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Features.Replication;

internal static class ReplicationAck
{
    public const string Header = "X-TS-Ack";
    public const string MediaType = "application/x-ts-ack";
    private const int ItemBytes = 34;

    public static byte[]? Encode<T>(T response)
    {
        var single = response as ReplicationPushResponse;
        var batch = response as ReplicationPushBatchResponse;
        if (single is null && batch is null) { return null; }
        var count = batch?.Results.Count ?? 1;
        if (count is < 1 or > ReplicationCompression.MaxPushBatchItems) { return null; }
        var node = single?.Node ?? batch!.Node;
        var nodeBytes = Encoding.UTF8.GetByteCount(node);
        if (nodeBytes is 0 or > 255) { return null; }
        var length = 3 + nodeBytes;
        for (var i = 0; i < count; i++)
        {
            var item = batch?.Results[i];
            var ack = single ?? item?.Response;
            if (ack is null || ack.Node != node || (item is not null &&
                (item.StatusCode != 200 || item.DatabaseKey != ack.DatabaseKey || item.ErrorCode is not null || item.ErrorMessage is not null)))
            {
                return null;
            }

            var bytes = Encoding.UTF8.GetByteCount(ack.DatabaseKey);
            if (bytes is 0 or > 255) { return null; }
            length += ItemBytes + bytes;
        }

        var data = new byte[length];
        data[0] = 1;
        data[1] = batch is null ? (byte)0 : (byte)count;
        data[2] = (byte)nodeBytes;
        var offset = 3 + Encoding.UTF8.GetBytes(node, data.AsSpan(3));
        for (var i = 0; i < count; i++)
        {
            var ack = single ?? batch!.Results[i].Response!;
            var span = data.AsSpan(offset);
            BinaryPrimitives.WriteInt32LittleEndian(span, ack.Applied);
            BinaryPrimitives.WriteInt32LittleEndian(span[4..], ack.Duplicates);
            BinaryPrimitives.WriteInt32LittleEndian(span[8..], ack.Superseded);
            BinaryPrimitives.WriteInt32LittleEndian(span[12..], ack.Deferred);
            BinaryPrimitives.WriteInt64LittleEndian(span[16..], ack.LocalHighWaterSeq);
            BinaryPrimitives.WriteInt64LittleEndian(span[24..], ack.MaxHlc);
            span[32] = ack.Relayed ? (byte)1 : (byte)0;
            span[33] = (byte)Encoding.UTF8.GetBytes(ack.DatabaseKey, span[ItemBytes..]);
            offset += ItemBytes + span[33];
        }

        return data;
    }

    public static T Decode<T>(ReadOnlySpan<byte> data) where T : class
    {
        if (data.Length < 3 || data[0] != 1 || data[1] > ReplicationCompression.MaxPushBatchItems ||
            (data[1] == 0 ? typeof(T) != typeof(ReplicationPushResponse) : typeof(T) != typeof(ReplicationPushBatchResponse)))
        {
            throw new JsonException("Unexpected acknowledgement version or shape.");
        }

        var results = data[1] == 0 ? null : new ReplicationPushBatchItemResult[data[1]];
        var node = ReadName(data[3..], data[2]);
        data = data[(3 + data[2])..];
        ReplicationPushResponse? ack = null;
        for (var i = 0; i < (results?.Length ?? 1); i++)
        {
            if (data.Length < ItemBytes || data[32] > 1) { throw new JsonException("Invalid acknowledgement item."); }
            var key = ReadName(data[ItemBytes..], data[33]);
            ack = new ReplicationPushResponse(node, key,
                BinaryPrimitives.ReadInt32LittleEndian(data), BinaryPrimitives.ReadInt32LittleEndian(data[4..]),
                BinaryPrimitives.ReadInt32LittleEndian(data[8..]), BinaryPrimitives.ReadInt32LittleEndian(data[12..]),
                BinaryPrimitives.ReadInt64LittleEndian(data[16..]), BinaryPrimitives.ReadInt64LittleEndian(data[24..]))
            {
                Relayed = data[32] == 1,
            };
            if (ack.Applied < 0 || ack.Duplicates < 0 || ack.Superseded < 0 || ack.Deferred < 0)
            {
                throw new JsonException("Invalid acknowledgement counts.");
            }

            if (results is not null) { results[i] = new(key, StatusCodes.Status200OK, Response: ack); }
            data = data[(ItemBytes + data[33])..];
        }

        if (!data.IsEmpty) { throw new JsonException("Trailing acknowledgement data."); }
        return results is null ? (T)(object)ack! : (T)(object)new ReplicationPushBatchResponse(node, results);
    }

    private static string ReadName(ReadOnlySpan<byte> data, int length)
    {
        if (length == 0 || length > data.Length || !System.Text.Unicode.Utf8.IsValid(data[..length]))
        {
            throw new JsonException("Invalid acknowledgement name.");
        }

        return Encoding.UTF8.GetString(data[..length]);
    }
}
