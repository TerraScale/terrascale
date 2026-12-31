using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private static ReadOnlySpan<byte> DeltaP0 => "{\"settings\":{\"name\":\""u8;
    private static ReadOnlySpan<byte> DeltaP1 => "\",\"version\":"u8;
    private static ReadOnlySpan<byte> DeltaP2 => ",\"attempts\":"u8;
    private static ReadOnlySpan<byte> DeltaP3 => ",\"visibility\":"u8;
    private static ReadOnlySpan<byte> DeltaP4 => ",\"enqueued\":"u8;
    private static ReadOnlySpan<byte> DeltaP5 => ",\"acknowledged\":"u8;
    private static ReadOnlySpan<byte> DeltaP6 => "},\"timestamp\":"u8;
    private static ReadOnlySpan<byte> DeltaP7 => ",\"changes\":["u8;
    private static ReadOnlySpan<byte> DeltaEnd => "]}"u8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy(ReadOnlySpan<byte> src, Span<byte> dst, ref int pos)
    {
        src.CopyTo(dst[pos..]);
        pos += src.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyAscii(string src, Span<byte> dst, ref int pos)
    {
        _ = Ascii.FromUtf16(src, dst.Slice(pos, src.Length), out var written);
        pos += written;
    }

    private static bool IsSafeJsonAscii(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c < 0x20 || c > 0x7E || c == '"' || c == '\\') { return false; }
        }
        return true;
    }

    private static int MeasureHeader(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp,
        Span<byte> verBuf, out int verLen, Span<byte> attBuf, out int attLen, Span<byte> visBuf, out int visLen,
        Span<byte> enqBuf, out int enqLen, Span<byte> ackBuf, out int ackLen, Span<byte> tsBuf, out int tsLen)
    {
        _ = Utf8Formatter.TryFormat(meta.Version, verBuf, out verLen);
        _ = Utf8Formatter.TryFormat(meta.Attempts, attBuf, out attLen);
        _ = Utf8Formatter.TryFormat(meta.Visibility, visBuf, out visLen);
        _ = Utf8Formatter.TryFormat(meta.Enqueued, enqBuf, out enqLen);
        _ = Utf8Formatter.TryFormat(meta.Acknowledged, ackBuf, out ackLen);
        _ = Utf8Formatter.TryFormat(timestamp, tsBuf, out tsLen);
        return DeltaP0.Length + queueUtf8.Length + DeltaP1.Length + verLen + DeltaP2.Length + attLen
            + DeltaP3.Length + visLen + DeltaP4.Length + enqLen + DeltaP5.Length + ackLen
            + DeltaP6.Length + tsLen + DeltaP7.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteHeaderDirect(Span<byte> dst, ref int pos, ReadOnlySpan<byte> queueUtf8,
        ReadOnlySpan<byte> ver, ReadOnlySpan<byte> att, ReadOnlySpan<byte> vis,
        ReadOnlySpan<byte> enq, ReadOnlySpan<byte> ack, ReadOnlySpan<byte> ts)
    {
        Copy(DeltaP0, dst, ref pos); Copy(queueUtf8, dst, ref pos); Copy(DeltaP1, dst, ref pos); Copy(ver, dst, ref pos);
        Copy(DeltaP2, dst, ref pos); Copy(att, dst, ref pos); Copy(DeltaP3, dst, ref pos); Copy(vis, dst, ref pos);
        Copy(DeltaP4, dst, ref pos); Copy(enq, dst, ref pos); Copy(DeltaP5, dst, ref pos); Copy(ack, dst, ref pos);
        Copy(DeltaP6, dst, ref pos); Copy(ts, dst, ref pos); Copy(DeltaP7, dst, ref pos);
    }

    private static byte[] SerializeSingleSendDeltaFast(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, string id, ReadOnlySpan<byte> bodyUtf8)
    {
        ReadOnlySpan<byte> c0 = "{\"id\":\""u8, c1 = "\",\"due\":"u8, c2 = ",\"body\":"u8, c3 = ",\"insert\":true}"u8;
        Span<byte> verBuf = stackalloc byte[20], attBuf = stackalloc byte[12], visBuf = stackalloc byte[12];
        Span<byte> enqBuf = stackalloc byte[20], ackBuf = stackalloc byte[20], tsBuf = stackalloc byte[20];
        var headerLen = MeasureHeader(in meta, queueUtf8, timestamp,
            verBuf, out var verLen, attBuf, out var attLen, visBuf, out var visLen,
            enqBuf, out var enqLen, ackBuf, out var ackLen, tsBuf, out var tsLen);
        var totalLen = headerLen + c0.Length + id.Length + c1.Length + tsLen + c2.Length + bodyUtf8.Length + c3.Length + DeltaEnd.Length;
        var output = GC.AllocateUninitializedArray<byte>(totalLen);
        var dst = output.AsSpan();
        var pos = 0;
        WriteHeaderDirect(dst, ref pos, queueUtf8, verBuf[..verLen], attBuf[..attLen], visBuf[..visLen], enqBuf[..enqLen], ackBuf[..ackLen], tsBuf[..tsLen]);
        Copy(c0, dst, ref pos);
        CopyAscii(id, dst, ref pos);
        Copy(c1, dst, ref pos);
        Copy(tsBuf[..tsLen], dst, ref pos);
        Copy(c2, dst, ref pos);
        Copy(bodyUtf8, dst, ref pos);
        Copy(c3, dst, ref pos);
        Copy(DeltaEnd, dst, ref pos);
        return output;
    }

    private static byte[] SerializeSingleSendDeltaGeneral(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp,
        string id, long due, ReadOnlySpan<byte> bodyUtf8, string? lane, string? token)
    {
        if (IsSafeJsonAscii(id) && (lane is null || IsSafeJsonAscii(lane)) && (token is null || IsSafeJsonAscii(token)))
        {
            ReadOnlySpan<byte> c0 = "{\"id\":\""u8, c1 = "\",\"due\":"u8, c2 = ",\"body\":"u8;
            ReadOnlySpan<byte> cLane = ",\"lane\":\""u8, cToken = ",\"token\":\""u8, c3 = ",\"insert\":true}"u8;
            Span<byte> verBuf = stackalloc byte[20], attBuf = stackalloc byte[12], visBuf = stackalloc byte[12];
            Span<byte> enqBuf = stackalloc byte[20], ackBuf = stackalloc byte[20], tsBuf = stackalloc byte[20];
            Span<byte> dueBuf = stackalloc byte[20];
            var headerLen = MeasureHeader(in meta, queueUtf8, timestamp,
                verBuf, out var verLen, attBuf, out var attLen, visBuf, out var visLen,
                enqBuf, out var enqLen, ackBuf, out var ackLen, tsBuf, out var tsLen);
            _ = Utf8Formatter.TryFormat(due, dueBuf, out var dueLen);
            var totalLen = headerLen + c0.Length + id.Length + c1.Length + dueLen + c2.Length + bodyUtf8.Length
                + (lane is not null ? cLane.Length + lane.Length + 1 : 0)
                + (token is not null ? cToken.Length + token.Length + 1 : 0)
                + c3.Length + DeltaEnd.Length;
            var output = GC.AllocateUninitializedArray<byte>(totalLen);
            var dst = output.AsSpan();
            var pos = 0;
            WriteHeaderDirect(dst, ref pos, queueUtf8, verBuf[..verLen], attBuf[..attLen], visBuf[..visLen], enqBuf[..enqLen], ackBuf[..ackLen], tsBuf[..tsLen]);
            Copy(c0, dst, ref pos);
            CopyAscii(id, dst, ref pos);
            Copy(c1, dst, ref pos);
            Copy(dueBuf[..dueLen], dst, ref pos);
            Copy(c2, dst, ref pos);
            Copy(bodyUtf8, dst, ref pos);
            if (lane is not null) { Copy(cLane, dst, ref pos); CopyAscii(lane, dst, ref pos); dst[pos++] = (byte)'"'; }
            if (token is not null) { Copy(cToken, dst, ref pos); CopyAscii(token, dst, ref pos); dst[pos++] = (byte)'"'; }
            Copy(c3, dst, ref pos);
            Copy(DeltaEnd, dst, ref pos);
            return output;
        }
        return SerializeSingleSendDeltaGeneralWriter(in meta, queueUtf8, timestamp, id, due, bodyUtf8, lane, token);
    }

    private static byte[] SerializeSingleSendDeltaGeneralWriter(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp,
        string id, long due, ReadOnlySpan<byte> bodyUtf8, string? lane, string? token)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        Span<byte> idBuf = stackalloc byte[32];
        try
        {
            WriteDeltaHeader(writer, in meta, queueUtf8, timestamp);
            writer.WriteStartObject();
            writer.WriteString("id"u8, EncodeAscii(id, idBuf));
            writer.WriteNumber("due"u8, due);
            writer.WritePropertyName("body"u8);
            writer.WriteRawValue(bodyUtf8, skipInputValidation: true);
            if (lane is not null) { writer.WriteString("lane"u8, lane); }
            if (token is not null) { writer.WriteString("token"u8, token); }
            writer.WriteBoolean("insert"u8, true);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeSendDeltaFast(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, ReadOnlySpan<SendEntry> entries, int totalBodyBytes)
    {
        ReadOnlySpan<byte> c0 = "{\"id\":\""u8, c1 = "\",\"due\":"u8, c2 = ",\"body\":"u8, c3 = ",\"insert\":true}"u8;
        Span<byte> verBuf = stackalloc byte[20], attBuf = stackalloc byte[12], visBuf = stackalloc byte[12];
        Span<byte> enqBuf = stackalloc byte[20], ackBuf = stackalloc byte[20], tsBuf = stackalloc byte[20];
        var headerLen = MeasureHeader(in meta, queueUtf8, timestamp,
            verBuf, out var verLen, attBuf, out var attLen, visBuf, out var visLen,
            enqBuf, out var enqLen, ackBuf, out var ackLen, tsBuf, out var tsLen);

        var idTotalLen = 0;
        for (var i = 0; i < entries.Length; i++) { idTotalLen += entries[i].Id.Length; }

        var totalLen = headerLen + entries.Length * (c0.Length + c1.Length + tsLen + c2.Length + c3.Length)
            + (entries.Length - 1) + idTotalLen + totalBodyBytes + DeltaEnd.Length;

        var output = GC.AllocateUninitializedArray<byte>(totalLen);
        var dst = output.AsSpan();
        var pos = 0;
        WriteHeaderDirect(dst, ref pos, queueUtf8, verBuf[..verLen], attBuf[..attLen], visBuf[..visLen], enqBuf[..enqLen], ackBuf[..ackLen], tsBuf[..tsLen]);

        var tsSlice = tsBuf[..tsLen];
        for (var i = 0; i < entries.Length; i++)
        {
            if (i > 0) { dst[pos++] = (byte)','; }
            ref readonly var entry = ref entries[i];
            Copy(c0, dst, ref pos);
            CopyAscii(entry.Id, dst, ref pos);
            Copy(c1, dst, ref pos);
            Copy(tsSlice, dst, ref pos);
            Copy(c2, dst, ref pos);
            Copy(entry.BodyUtf8Span(), dst, ref pos);
            Copy(c3, dst, ref pos);
        }

        Copy(DeltaEnd, dst, ref pos);
        return output;
    }

    private static byte[] SerializeSendDeltaFastGeneral(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, ReadOnlySpan<SendEntry> entries, int totalBodyBytes, long? keyExpires = null)
    {
        ReadOnlySpan<byte> c0 = "{\"id\":\""u8, c1 = "\",\"due\":"u8, c2 = ",\"body\":"u8;
        ReadOnlySpan<byte> cLane = ",\"lane\":\""u8, cToken = ",\"token\":\""u8, c3 = ",\"insert\":true}"u8;
        Span<byte> verBuf = stackalloc byte[20], attBuf = stackalloc byte[12], visBuf = stackalloc byte[12];
        Span<byte> enqBuf = stackalloc byte[20], ackBuf = stackalloc byte[20], tsBuf = stackalloc byte[20];
        Span<byte> dueBuf = stackalloc byte[20];
        var headerLen = MeasureHeader(in meta, queueUtf8, timestamp,
            verBuf, out var verLen, attBuf, out var attLen, visBuf, out var visLen,
            enqBuf, out var enqLen, ackBuf, out var ackLen, tsBuf, out var tsLen);

        var itemsLen = entries.Length - 1 + totalBodyBytes
            + entries.Length * (c0.Length + c1.Length + c2.Length + c3.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            ref readonly var entry = ref entries[i];
            if (!IsSafeJsonAscii(entry.Id)
                || (entry.Lane is not null && !IsSafeJsonAscii(entry.Lane))
                || (entry.Token is not null && !IsSafeJsonAscii(entry.Token))
                || entry.Tenant is not null || entry.AttemptLimit is not null || entry.Traceparent is not null || entry.GuestKey is not null
                || entry.Priority != 0 || entry.Expires is not null || keyExpires is not null)
            {
                return SerializeSendDeltaWriter(in meta, queueUtf8, timestamp, entries, keyExpires);
            }
            _ = Utf8Formatter.TryFormat(entry.Due, dueBuf, out var dueLen);
            itemsLen += entry.Id.Length + dueLen;
            if (entry.Lane is not null) { itemsLen += cLane.Length + entry.Lane.Length + 1; }
            if (entry.Token is not null) { itemsLen += cToken.Length + entry.Token.Length + 1; }
        }

        var output = GC.AllocateUninitializedArray<byte>(headerLen + itemsLen + DeltaEnd.Length);
        var dst = output.AsSpan();
        var pos = 0;
        WriteHeaderDirect(dst, ref pos, queueUtf8, verBuf[..verLen], attBuf[..attLen], visBuf[..visLen], enqBuf[..enqLen], ackBuf[..ackLen], tsBuf[..tsLen]);
        for (var i = 0; i < entries.Length; i++)
        {
            if (i > 0) { dst[pos++] = (byte)','; }
            ref readonly var entry = ref entries[i];
            Copy(c0, dst, ref pos);
            CopyAscii(entry.Id, dst, ref pos);
            Copy(c1, dst, ref pos);
            _ = Utf8Formatter.TryFormat(entry.Due, dueBuf, out var dueLen);
            Copy(dueBuf[..dueLen], dst, ref pos);
            Copy(c2, dst, ref pos);
            Copy(entry.BodyUtf8Span(), dst, ref pos);
            if (entry.Lane is not null) { Copy(cLane, dst, ref pos); CopyAscii(entry.Lane, dst, ref pos); dst[pos++] = (byte)'"'; }
            if (entry.Token is not null) { Copy(cToken, dst, ref pos); CopyAscii(entry.Token, dst, ref pos); dst[pos++] = (byte)'"'; }
            Copy(c3, dst, ref pos);
        }
        Copy(DeltaEnd, dst, ref pos);
        return output;
    }

    private static byte[] SerializeSendDeltaWriter(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, ReadOnlySpan<SendEntry> entries, long? keyExpires)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        Span<byte> idBuf = stackalloc byte[32];
        try
        {
            WriteDeltaHeader(writer, in meta, queueUtf8, timestamp);
            for (var i = 0; i < entries.Length; i++)
            {
                ref readonly var entry = ref entries[i];
                writer.WriteStartObject();
                writer.WriteString("id"u8, EncodeAscii(entry.Id, idBuf));
                writer.WriteNumber("due"u8, entry.Due);
                writer.WritePropertyName("body"u8);
                writer.WriteRawValue(entry.BodyUtf8Span(), skipInputValidation: true);
                if (entry.Lane is not null) { writer.WriteString("lane"u8, entry.Lane); }
                if (entry.Token is not null) { writer.WriteString("token"u8, entry.Token); }
                if (entry.Tenant is not null) { writer.WriteString("tenant"u8, entry.Tenant); }
                if (entry.AttemptLimit is { } limit) { writer.WriteNumber("attemptLimit"u8, limit); }
                if (entry.Traceparent is not null) { writer.WriteString("traceparent"u8, entry.Traceparent); }
                if (entry.GuestKey is not null) { writer.WriteString("guestKey"u8, entry.GuestKey); }
                if (entry.Priority != 0) { writer.WriteNumber("priority"u8, entry.Priority); }
                if (entry.Expires is { } expires) { writer.WriteNumber("expires"u8, expires); }
                if (entry.Token is not null && keyExpires is { } ends) { writer.WriteNumber("keyExpires"u8, ends); }
                writer.WriteBoolean("insert"u8, true);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeEmptyDeltaFast(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp)
    {
        if (meta.Deleted)
        {
            return SerializeEmptyDeltaWriter(in meta, queueUtf8, timestamp);
        }
        Span<byte> verBuf = stackalloc byte[20], attBuf = stackalloc byte[12], visBuf = stackalloc byte[12];
        Span<byte> enqBuf = stackalloc byte[20], ackBuf = stackalloc byte[20], tsBuf = stackalloc byte[20];
        var headerLen = MeasureHeader(in meta, queueUtf8, timestamp,
            verBuf, out var verLen, attBuf, out var attLen, visBuf, out var visLen,
            enqBuf, out var enqLen, ackBuf, out var ackLen, tsBuf, out var tsLen);
        var output = GC.AllocateUninitializedArray<byte>(headerLen + DeltaEnd.Length);
        var dst = output.AsSpan();
        var pos = 0;
        WriteHeaderDirect(dst, ref pos, queueUtf8, verBuf[..verLen], attBuf[..attLen], visBuf[..visLen], enqBuf[..enqLen], ackBuf[..ackLen], tsBuf[..tsLen]);
        Copy(DeltaEnd, dst, ref pos);
        return output;
    }

    private static byte[] SerializeEmptyDeltaWriter(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, in meta, queueUtf8, timestamp);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeSingleRemoveDeltaFast(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, string id, bool ack = true)
    {
        if (meta.Deleted || !IsSafeJsonAscii(id)) { return SerializeSingleRemoveDeltaWriter(in meta, queueUtf8, timestamp, id, ack); }
        ReadOnlySpan<byte> c0 = "{\"id\":\""u8, c1 = "\",\"due\":"u8;
        var c2 = ack ? ",\"remove\":true,\"ack\":true}"u8 : ",\"remove\":true}"u8;
        Span<byte> verBuf = stackalloc byte[20], attBuf = stackalloc byte[12], visBuf = stackalloc byte[12];
        Span<byte> enqBuf = stackalloc byte[20], ackBuf = stackalloc byte[20], tsBuf = stackalloc byte[20];
        var headerLen = MeasureHeader(in meta, queueUtf8, timestamp,
            verBuf, out var verLen, attBuf, out var attLen, visBuf, out var visLen,
            enqBuf, out var enqLen, ackBuf, out var ackLen, tsBuf, out var tsLen);
        var totalLen = headerLen + c0.Length + id.Length + c1.Length + tsLen + c2.Length + DeltaEnd.Length;
        var output = GC.AllocateUninitializedArray<byte>(totalLen);
        var dst = output.AsSpan();
        var pos = 0;
        WriteHeaderDirect(dst, ref pos, queueUtf8, verBuf[..verLen], attBuf[..attLen], visBuf[..visLen], enqBuf[..enqLen], ackBuf[..ackLen], tsBuf[..tsLen]);
        Copy(c0, dst, ref pos);
        CopyAscii(id, dst, ref pos);
        Copy(c1, dst, ref pos);
        Copy(tsBuf[..tsLen], dst, ref pos);
        Copy(c2, dst, ref pos);
        Copy(DeltaEnd, dst, ref pos);
        return output;
    }

    private static byte[] SerializeSingleRemoveDeltaWriter(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, string id, bool ack = true)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, in meta, queueUtf8, timestamp);
            writer.WriteStartObject();
            writer.WriteString("id"u8, id);
            writer.WriteNumber("due"u8, timestamp);
            writer.WriteBoolean("remove"u8, true);
            if (ack) { writer.WriteBoolean("ack"u8, true); }
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeSingleUpdateDeltaFast(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp,
        string id, long due, int attempt, string? lease, bool dead)
    {
        if (!IsSafeJsonAscii(id) || (lease is not null && !IsSafeJsonAscii(lease)))
        {
            return SerializeSingleUpdateDeltaWriter(in meta, queueUtf8, timestamp, id, due, attempt, lease, dead);
        }
        ReadOnlySpan<byte> c0 = "{\"id\":\""u8, c1 = "\",\"due\":"u8, cAtt = ",\"attempt\":"u8;
        ReadOnlySpan<byte> cLease = ",\"lease\":\""u8, cDead = ",\"dead\":true"u8;
        Span<byte> verBuf = stackalloc byte[20], attBuf = stackalloc byte[12], visBuf = stackalloc byte[12];
        Span<byte> enqBuf = stackalloc byte[20], ackBuf = stackalloc byte[20], tsBuf = stackalloc byte[20];
        Span<byte> dueBuf = stackalloc byte[20], itemAttBuf = stackalloc byte[12];
        var headerLen = MeasureHeader(in meta, queueUtf8, timestamp,
            verBuf, out var verLen, attBuf, out var attLen, visBuf, out var visLen,
            enqBuf, out var enqLen, ackBuf, out var ackLen, tsBuf, out var tsLen);
        _ = Utf8Formatter.TryFormat(due, dueBuf, out var dueLen);
        var itemAttLen = 0;
        if (attempt != 0) { _ = Utf8Formatter.TryFormat(attempt, itemAttBuf, out itemAttLen); }

        var totalLen = headerLen + c0.Length + id.Length + c1.Length + dueLen
            + (attempt != 0 ? cAtt.Length + itemAttLen : 0)
            + (lease is not null ? cLease.Length + lease.Length + 1 : 0)
            + (dead ? cDead.Length : 0) + 1 + DeltaEnd.Length;

        var output = GC.AllocateUninitializedArray<byte>(totalLen);
        var dst = output.AsSpan();
        var pos = 0;
        WriteHeaderDirect(dst, ref pos, queueUtf8, verBuf[..verLen], attBuf[..attLen], visBuf[..visLen], enqBuf[..enqLen], ackBuf[..ackLen], tsBuf[..tsLen]);
        Copy(c0, dst, ref pos);
        CopyAscii(id, dst, ref pos);
        Copy(c1, dst, ref pos);
        Copy(dueBuf[..dueLen], dst, ref pos);
        if (attempt != 0) { Copy(cAtt, dst, ref pos); Copy(itemAttBuf[..itemAttLen], dst, ref pos); }
        if (lease is not null) { Copy(cLease, dst, ref pos); CopyAscii(lease, dst, ref pos); dst[pos++] = (byte)'"'; }
        if (dead) { Copy(cDead, dst, ref pos); }
        dst[pos++] = (byte)'}';
        Copy(DeltaEnd, dst, ref pos);
        return output;
    }

    private static byte[] SerializeSingleUpdateDeltaWriter(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp,
        string id, long due, int attempt, string? lease, bool dead)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, in meta, queueUtf8, timestamp);
            writer.WriteStartObject();
            writer.WriteString("id"u8, id);
            writer.WriteNumber("due"u8, due);
            if (attempt != 0) { writer.WriteNumber("attempt"u8, attempt); }
            if (lease is not null) { writer.WriteString("lease"u8, lease); }
            if (dead) { writer.WriteBoolean("dead"u8, true); }
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeUpdateBatchDeltaFast(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, List<UpdateEntry> updates)
    {
        if (updates.Count == 1)
        {
            var single = updates[0];
            if (single.Reason is not null) { return SerializeUpdateBatchDeltaWriter(in meta, queueUtf8, timestamp, updates); }
            return SerializeSingleUpdateDeltaFast(in meta, queueUtf8, timestamp, single.Id, single.Due, single.Attempt, single.Lease, single.Dead);
        }

        ReadOnlySpan<byte> c0 = "{\"id\":\""u8, c1 = "\",\"due\":"u8, cAtt = ",\"attempt\":"u8;
        ReadOnlySpan<byte> cLease = ",\"lease\":\""u8, cDead = ",\"dead\":true"u8;
        Span<byte> verBuf = stackalloc byte[20], attBuf = stackalloc byte[12], visBuf = stackalloc byte[12];
        Span<byte> enqBuf = stackalloc byte[20], ackBuf = stackalloc byte[20], tsBuf = stackalloc byte[20];
        Span<byte> numBuf = stackalloc byte[20];
        var headerLen = MeasureHeader(in meta, queueUtf8, timestamp,
            verBuf, out var verLen, attBuf, out var attLen, visBuf, out var visLen,
            enqBuf, out var enqLen, ackBuf, out var ackLen, tsBuf, out var tsLen);

        var itemsLen = updates.Count - 1;
        for (var i = 0; i < updates.Count; i++)
        {
            var item = updates[i];
            if (item.Reason is not null || !IsSafeJsonAscii(item.Id) || (item.Lease is not null && !IsSafeJsonAscii(item.Lease)))
            {
                return SerializeUpdateBatchDeltaWriter(in meta, queueUtf8, timestamp, updates);
            }
            _ = Utf8Formatter.TryFormat(item.Due, numBuf, out var dueLen);
            itemsLen += c0.Length + item.Id.Length + c1.Length + dueLen + 1;
            if (item.Attempt != 0) { _ = Utf8Formatter.TryFormat(item.Attempt, numBuf, out var aLen); itemsLen += cAtt.Length + aLen; }
            if (item.Lease is not null) { itemsLen += cLease.Length + item.Lease.Length + 1; }
            if (item.Dead) { itemsLen += cDead.Length; }
        }

        var output = GC.AllocateUninitializedArray<byte>(headerLen + itemsLen + DeltaEnd.Length);
        var dst = output.AsSpan();
        var pos = 0;
        WriteHeaderDirect(dst, ref pos, queueUtf8, verBuf[..verLen], attBuf[..attLen], visBuf[..visLen], enqBuf[..enqLen], ackBuf[..ackLen], tsBuf[..tsLen]);
        for (var i = 0; i < updates.Count; i++)
        {
            if (i > 0) { dst[pos++] = (byte)','; }
            var item = updates[i];
            Copy(c0, dst, ref pos);
            CopyAscii(item.Id, dst, ref pos);
            Copy(c1, dst, ref pos);
            _ = Utf8Formatter.TryFormat(item.Due, numBuf, out var dueLen);
            Copy(numBuf[..dueLen], dst, ref pos);
            if (item.Attempt != 0)
            {
                Copy(cAtt, dst, ref pos);
                _ = Utf8Formatter.TryFormat(item.Attempt, numBuf, out var aLen);
                Copy(numBuf[..aLen], dst, ref pos);
            }
            if (item.Lease is not null) { Copy(cLease, dst, ref pos); CopyAscii(item.Lease, dst, ref pos); dst[pos++] = (byte)'"'; }
            if (item.Dead) { Copy(cDead, dst, ref pos); }
            dst[pos++] = (byte)'}';
        }
        Copy(DeltaEnd, dst, ref pos);
        return output;
    }

    private static byte[] SerializeUpdateBatchDeltaWriter(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, List<UpdateEntry> updates, bool released = false)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, in meta, queueUtf8, timestamp);
            for (var i = 0; i < updates.Count; i++)
            {
                var item = updates[i];
                writer.WriteStartObject();
                writer.WriteString("id"u8, item.Id);
                writer.WriteNumber("due"u8, item.Due);
                if (item.Attempt != 0) { writer.WriteNumber("attempt"u8, item.Attempt); }
                if (item.Lease is not null) { writer.WriteString("lease"u8, item.Lease); }
                if (item.Dead) { writer.WriteBoolean("dead"u8, true); }
                if (released) { writer.WriteBoolean("released"u8, true); }
                if (item.Reason is not null) { writer.WriteString("deadReason"u8, item.Reason); }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeSingleUpdateDeltaWithMetaWriter(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp,
        string id, long due, int attempt, string? lease, bool dead, string? error, string? deadReason, bool released)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, in meta, queueUtf8, timestamp);
            writer.WriteStartObject();
            writer.WriteString("id"u8, id);
            writer.WriteNumber("due"u8, due);
            if (attempt != 0) { writer.WriteNumber("attempt"u8, attempt); }
            if (lease is not null) { writer.WriteString("lease"u8, lease); }
            if (dead) { writer.WriteBoolean("dead"u8, true); }
            if (error is not null) { writer.WriteString("error"u8, error); }
            if (released) { writer.WriteBoolean("released"u8, true); }
            if (deadReason is not null) { writer.WriteString("deadReason"u8, deadReason); }
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeRemoveBatchDeltaFast(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, List<string> ids, bool ack = false)
    {
        if (meta.Deleted || ids.Count == 0)
        {
            return SerializeRemoveBatchDeltaWriter(in meta, queueUtf8, timestamp, ids, ack);
        }
        if (ids.Count == 1)
        {
            return SerializeSingleRemoveDeltaFast(in meta, queueUtf8, timestamp, ids[0], ack);
        }
        ReadOnlySpan<byte> c0 = "{\"id\":\""u8, c1 = "\",\"due\":"u8;
        var c2 = ack ? ",\"remove\":true,\"ack\":true}"u8 : ",\"remove\":true}"u8;
        Span<byte> verBuf = stackalloc byte[20], attBuf = stackalloc byte[12], visBuf = stackalloc byte[12];
        Span<byte> enqBuf = stackalloc byte[20], ackBuf = stackalloc byte[20], tsBuf = stackalloc byte[20];
        var headerLen = MeasureHeader(in meta, queueUtf8, timestamp,
            verBuf, out var verLen, attBuf, out var attLen, visBuf, out var visLen,
            enqBuf, out var enqLen, ackBuf, out var ackLen, tsBuf, out var tsLen);
        var idTotal = 0;
        for (var i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            if (!IsSafeJsonAscii(id)) { return SerializeRemoveBatchDeltaWriter(in meta, queueUtf8, timestamp, ids, ack); }
            idTotal += id.Length;
        }
        var totalLen = headerLen + ids.Count * (c0.Length + c1.Length + tsLen + c2.Length) + (ids.Count - 1) + idTotal + DeltaEnd.Length;
        var output = GC.AllocateUninitializedArray<byte>(totalLen);
        var dst = output.AsSpan();
        var pos = 0;
        WriteHeaderDirect(dst, ref pos, queueUtf8, verBuf[..verLen], attBuf[..attLen], visBuf[..visLen], enqBuf[..enqLen], ackBuf[..ackLen], tsBuf[..tsLen]);
        var tsSlice = tsBuf[..tsLen];
        for (var i = 0; i < ids.Count; i++)
        {
            if (i > 0) { dst[pos++] = (byte)','; }
            Copy(c0, dst, ref pos);
            CopyAscii(ids[i], dst, ref pos);
            Copy(c1, dst, ref pos);
            Copy(tsSlice, dst, ref pos);
            Copy(c2, dst, ref pos);
        }
        Copy(DeltaEnd, dst, ref pos);
        return output;
    }

    private static byte[] SerializeRemoveBatchDeltaWriter(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, List<string> ids, bool ack = false)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, in meta, queueUtf8, timestamp);
            for (var i = 0; i < ids.Count; i++)
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, ids[i]);
                writer.WriteNumber("due"u8, timestamp);
                writer.WriteBoolean("remove"u8, true);
                if (ack) { writer.WriteBoolean("ack"u8, true); }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeReplayBatchDeltaWriter(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, List<string> ids)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, in meta, queueUtf8, timestamp);
            for (var i = 0; i < ids.Count; i++)
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, ids[i]);
                writer.WriteNumber("due"u8, timestamp);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static void WriteDeltaHeader(Utf8JsonWriter writer, in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("settings"u8);
        writer.WriteString("name"u8, queueUtf8);
        writer.WriteNumber("version"u8, meta.Version);
        writer.WriteNumber("attempts"u8, meta.Attempts);
        writer.WriteNumber("visibility"u8, meta.Visibility);
        writer.WriteNumber("enqueued"u8, meta.Enqueued);
        writer.WriteNumber("acknowledged"u8, meta.Acknowledged);
        if (meta.Deleted) { writer.WriteBoolean("deleted"u8, true); }
        writer.WriteEndObject();
        writer.WriteNumber("timestamp"u8, timestamp);
        writer.WriteStartArray("changes"u8);
    }
}
