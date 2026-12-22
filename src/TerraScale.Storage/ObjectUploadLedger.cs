using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TerraScale.Storage;

internal sealed record ObjectUploadHour(long Hour)
{
    public long Bytes { get; set; }

    public long Puts { get; set; }

    public long CustomerBytes { get; set; }

    public long CustomerPuts { get; set; }

    public long LocalBytes { get; set; }

    public long Databases { get; set; }
}

internal sealed record ObjectUploadLedgerState(
    long Sequence,
    long RefusedTotal,
    bool Exhausted,
    long BlockedBytes,
    long BlockedPuts,
    IReadOnlyList<ObjectUploadHour> Hours);

internal readonly record struct ObjectUploadLedgerEmpty;

internal readonly record struct ObjectUploadLedgerCorrupt;

internal readonly union ObjectUploadLedgerRead(ObjectUploadLedgerState, ObjectUploadLedgerEmpty, ObjectUploadLedgerCorrupt);

internal sealed class ObjectUploadLedger : IDisposable
{
    private const int SlotBytes = 8192;

    private const int SlotCount = 2;

    private const int ChecksumChars = 64;

    private readonly SafeFileHandle _handle;

    private ObjectUploadLedger(SafeFileHandle handle) => _handle = handle;

    public static ObjectUploadLedger Open(string path)
    {
        DurableFiles.CreateDirectory(Path.GetDirectoryName(path) ?? throw new IOException($"Path '{path}' has no parent directory."));
        var created = !File.Exists(path);
        var handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (created)
            {
                DurableFiles.SyncDirectory(Path.GetDirectoryName(path)!);
            }

            return new ObjectUploadLedger(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public ObjectUploadLedgerRead Read()
    {
        if (RandomAccess.GetLength(_handle) == 0)
        {
            return new ObjectUploadLedgerEmpty();
        }

        ObjectUploadLedgerState? newest = null;
        var slot = new byte[SlotBytes];
        for (var i = 0; i < SlotCount; i++)
        {
            var filled = 0;
            while (filled < SlotBytes)
            {
                var read = RandomAccess.Read(_handle, slot.AsSpan(filled), ((long)i * SlotBytes) + filled);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            if (Decode(slot.AsSpan(0, filled)) is { } state && (newest is null || state.Sequence > newest.Sequence))
            {
                newest = state;
            }
        }

        return newest is not null ? newest : new ObjectUploadLedgerCorrupt();
    }

    public void Write(ObjectUploadLedgerState state, bool durable)
    {
        var slot = new byte[SlotBytes];
        slot.AsSpan().Fill((byte)' ');
        var body = JsonSerializer.SerializeToUtf8Bytes(state);
        body.CopyTo(slot.AsSpan(ChecksumChars));
        Encoding.ASCII.GetBytes(Checksum(slot.AsSpan(ChecksumChars)), slot);
        RandomAccess.Write(_handle, slot, state.Sequence % SlotCount * SlotBytes);
        if (durable)
        {
            RandomAccess.FlushToDisk(_handle);
        }
    }

    public void Dispose() => _handle.Dispose();

    private static string Checksum(ReadOnlySpan<byte> body) => Convert.ToHexStringLower(SHA256.HashData(body));

    private static ObjectUploadLedgerState? Decode(ReadOnlySpan<byte> slot)
    {
        if (slot.Length != SlotBytes
            || !string.Equals(Encoding.ASCII.GetString(slot[..ChecksumChars]), Checksum(slot[ChecksumChars..]), StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ObjectUploadLedgerState>(slot[ChecksumChars..]) is { Hours: not null } state ? state : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
