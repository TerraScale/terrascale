using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Replication;

internal static partial class OpLogWriter
{
    internal const int MinOpLogCompressBytes = 256;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsCompressibleDocOp(string kind) =>
        ReferenceEquals(kind, OpLogKinds.DocumentInsert)
        || ReferenceEquals(kind, OpLogKinds.DocumentUpdate)
        || ReferenceEquals(kind, OpLogKinds.DocumentUpsert)
        || string.Equals(kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal)
        || string.Equals(kind, OpLogKinds.DocumentUpdate, StringComparison.Ordinal)
        || string.Equals(kind, OpLogKinds.DocumentUpsert, StringComparison.Ordinal);

    internal static object TryCompressPayloadObject(string kind, string payload, bool compressPayload)
    {
        if (!compressPayload || payload.Length < MinOpLogCompressBytes || !IsCompressibleDocOp(kind))
        {
            return payload;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(payload.Length);
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var len = Encoding.UTF8.GetBytes(payload, rented);
            return PayloadCodec.TryCompressStandalone(rented.AsSpan(0, len), out var compressed, MinOpLogCompressBytes)
                ? compressed
                : payload;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindPayloadNative(nint pStmt, int idx, in PendingOp op, bool compressPayload)
    {
        if (compressPayload && IsCompressibleDocOp(op.Kind))
        {
            if (op.PayloadUtf8 is { Length: >= MinOpLogCompressBytes } utf8
                && PayloadCodec.TryCompressStandalone(utf8, out var compressed, MinOpLogCompressBytes))
            {
                _ = NativeSqlite.BindBlob(pStmt, idx, compressed);
                return;
            }

            if (op.PayloadUtf8 is null && op.Payload.Length >= MinOpLogCompressBytes
                && TryCompressString(op.Payload, out var compressedText))
            {
                _ = NativeSqlite.BindBlob(pStmt, idx, compressedText);
                return;
            }
        }

        BindPayloadNative(pStmt, idx, in op);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindPayload(sqlite3_stmt stmt, nint pStmt, int idx, in PendingOp op, bool compressPayload)
    {
        if (compressPayload && IsCompressibleDocOp(op.Kind))
        {
            if (op.PayloadUtf8 is { Length: >= MinOpLogCompressBytes } utf8
                && PayloadCodec.TryCompressStandalone(utf8, out var compressed, MinOpLogCompressBytes))
            {
                if (pStmt != 0) { _ = NativeSqlite.BindBlob(pStmt, idx, compressed); }
                else { raw.sqlite3_bind_blob(stmt, idx, compressed); }
                return;
            }

            if (op.PayloadUtf8 is null && op.Payload.Length >= MinOpLogCompressBytes
                && TryCompressString(op.Payload, out var compressedText))
            {
                if (pStmt != 0) { _ = NativeSqlite.BindBlob(pStmt, idx, compressedText); }
                else { raw.sqlite3_bind_blob(stmt, idx, compressedText); }
                return;
            }
        }

        BindPayload(stmt, pStmt, idx, in op);
    }

    private static bool TryCompressString(string text, out byte[] compressed)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var len = Encoding.UTF8.GetBytes(text, rented);
            return PayloadCodec.TryCompressStandalone(rented.AsSpan(0, len), out compressed, MinOpLogCompressBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
