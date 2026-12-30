using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Consistency;

internal sealed class StrongLog : IDisposable
{
    private const string Member = "member";
    private const string Term = "term";
    private const string Candidate = "candidate";
    private const string Operations = "ops";
    private const string Abort = "abort";
    private const int ChecksumLength = 16;

    private readonly string _path;
    private readonly List<Held> _held = [];
    private SafeFileHandle _handle;
    private long _length;
    private bool _unusable;

    private StrongLog(string path, SafeFileHandle handle)
    {
        _path = path;
        _handle = handle;
    }

    public readonly record struct Held(long Index, long Attempt, long LastSeq, string LastOpId, long Offset, int Bytes);

    private sealed record Line(string Kind, StrongOwner? Entry = null, long Index = 0, StrongRecord? Record = null);

    public StrongOwner? Entry { get; private set; }

    public StrongOwner? Next { get; private set; }

    public long LastIndex { get; private set; }

    public long LastAttempt { get; private set; }

    public int HeldCount => _held.Count;

    public bool Faulted { get; private set; }

    public string? LastHeldOpId => _held.Count > 0 ? _held[^1].LastOpId : null;

    public long HeldBytes { get; private set; }

    public static StrongLog Open(string path)
    {
        var created = !File.Exists(path);
        var handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (created)
        {
            DocumentEngine.SyncDirectory(Path.GetDirectoryName(path)!);
        }

        var log = new StrongLog(path, handle);
        try
        {
            log.Load();
            return log;
        }
        catch
        {
            log.Dispose();
            throw;
        }
    }

    public void Join(StrongOwner entry, long index)
    {
        Write(new Line(Member, entry, index));
        Rewrite(static _ => false);
    }

    public void Confirm(StrongOwner entry) => Write(new Line(Term, entry));

    public void Propose(StrongOwner entry) => Write(new Line(Candidate, entry));

    public void Append(StrongRecord record) => Write(new Line(Operations, Record: record));

    public void Withdraw(long index) => Write(new Line(Abort, Index: index));

    public bool HoldsOperation(string opId) => _held.Exists(held => string.Equals(held.LastOpId, opId, StringComparison.Ordinal));

    public IReadOnlyList<StrongRecord> ReadHeld()
    {
        var records = new List<StrongRecord>(_held.Count);
        foreach (var held in _held)
        {
            var buffer = new byte[held.Bytes];
            ReadExactly(buffer, held.Offset);
            if (Parse(buffer) is not { Record: { } record })
            {
                throw new InvalidDataException($"The strong log '{_path}' cannot be read back.");
            }

            records.Add(record);
        }

        return records;
    }

    public int CountThrough(long appliedSeq)
    {
        var count = 0;
        while (count < _held.Count && _held[count].LastSeq <= appliedSeq)
        {
            count++;
        }

        return count;
    }

    public void DropFirst(int count)
    {
        if (count <= 0)
        {
            return;
        }

        var last = _held[Math.Min(count, _held.Count) - 1].Index;
        Rewrite(held => held.Index > last);
    }

    public void Dispose() => _handle.Dispose();

    public void Delete()
    {
        Dispose();
        File.Delete(_path);
    }

    private void Load()
    {
        var length = RandomAccess.GetLength(_handle);
        var content = new byte[length];
        ReadExactly(content, 0);
        var start = 0;
        while (start < content.Length)
        {
            var end = Array.IndexOf(content, (byte)'\n', start);
            if (end < 0 || Parse(content.AsSpan(start, end - start + 1)) is not { } line)
            {
                break;
            }

            Note(line, start, end - start + 1);
            start = end + 1;
        }

        _length = start;
        if (start < content.Length)
        {
            RandomAccess.SetLength(_handle, start);
            RandomAccess.FlushToDisk(_handle);
        }
    }

    private void Note(Line line, long offset, int bytes)
    {
        switch (line.Kind)
        {
            case Member:
                Entry = line.Entry;
                Next = null;
                _held.Clear();
                HeldBytes = 0;
                LastIndex = line.Index;
                LastAttempt = 0;
                break;
            case Term:
                Entry = line.Entry;
                Next = null;
                break;
            case Candidate:
                Next = line.Entry;
                break;
            case Abort:
                RemoveFrom(line.Index);
                LastIndex = line.Index - 1;
                break;
            case Operations when line.Record is { } record:
                RemoveFrom(record.Index);
                _held.Add(new Held(record.Index, record.Attempt, record.Entries.Count == 0 ? 0 : record.Entries[^1].Seq, record.Entries.Count == 0 ? string.Empty : record.Entries[^1].OpId, offset, bytes));
                HeldBytes += bytes;
                LastIndex = record.Index;
                LastAttempt = record.Attempt;
                break;
        }
    }

    private void RemoveFrom(long index)
    {
        while (_held.Count > 0 && _held[^1].Index >= index)
        {
            HeldBytes -= _held[^1].Bytes;
            _held.RemoveAt(_held.Count - 1);
        }
    }

    private void Write(Line line)
    {
        Faulted = true;
        if (_unusable)
        {
            throw new IOException($"The strong log '{_path}' could not be made durable; restart the server.");
        }

        var bytes = Encode(line);
        try
        {
            RandomAccess.Write(_handle, bytes, _length);
            RandomAccess.FlushToDisk(_handle);
        }
        catch (IOException)
        {
            RandomAccess.SetLength(_handle, _length);
            throw;
        }

        Note(line, _length, bytes.Length);
        _length += bytes.Length;
        Faulted = false;
    }

    private void Rewrite(Func<Held, bool> keep)
    {
        var kept = _held.Where(keep).ToList();
        var temporary = _path + ".tmp";
        var handle = File.OpenHandle(temporary, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        var lines = new List<(Held Held, long Offset)>(kept.Count);
        long length = 0;
        try
        {
            var baseIndex = kept.Count > 0 ? kept[0].Index - 1 : LastIndex;
            if (Entry is { } entry)
            {
                length += Put(handle, Encode(new Line(Member, entry, baseIndex)), length);
            }

            if (Next is { } next)
            {
                length += Put(handle, Encode(new Line(Candidate, next)), length);
            }

            foreach (var held in kept)
            {
                var buffer = new byte[held.Bytes];
                ReadExactly(buffer, held.Offset);
                lines.Add((held, length));
                length += Put(handle, buffer, length);
            }

            RandomAccess.FlushToDisk(handle);
            File.Move(temporary, _path, overwrite: true);
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        _handle.Dispose();
        _handle = handle;
        _length = length;
        _held.Clear();
        _held.AddRange(lines.Select(static line => line.Held with { Offset = line.Offset }));
        HeldBytes = _held.Sum(static held => (long)held.Bytes);
        _unusable = true;
        DocumentEngine.SyncDirectory(Path.GetDirectoryName(_path)!);
        _unusable = false;
    }

    private static int Put(SafeFileHandle handle, byte[] bytes, long offset)
    {
        RandomAccess.Write(handle, bytes, offset);
        return bytes.Length;
    }

    private void ReadExactly(Span<byte> buffer, long offset)
    {
        while (!buffer.IsEmpty)
        {
            var read = RandomAccess.Read(_handle, buffer, offset);
            if (read == 0)
            {
                throw new EndOfStreamException($"The strong log '{_path}' ended early.");
            }

            buffer = buffer[read..];
            offset += read;
        }
    }

    private static byte[] Encode(Line line)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(line, ServerJson.Options);
        var bytes = new byte[ChecksumLength + json.Length + 1];
        Encoding.ASCII.GetBytes(Checksum(json), bytes);
        json.CopyTo(bytes, ChecksumLength);
        bytes[^1] = (byte)'\n';
        return bytes;
    }

    private static Line? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length <= ChecksumLength + 1)
        {
            return null;
        }

        var json = bytes[ChecksumLength..^1];
        if (!string.Equals(Encoding.ASCII.GetString(bytes[..ChecksumLength]), Checksum(json), StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Line>(json, ServerJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Checksum(ReadOnlySpan<byte> json) =>
        Convert.ToHexStringLower(SHA256.HashData(json).AsSpan(0, ChecksumLength / 2));
}
