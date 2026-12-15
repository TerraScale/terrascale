using TerraScale.Engine.Replication;

namespace TerraScale.Engine.Storage;

public sealed partial class DbLeaseSlot
{
    private const int MaxConfirmedRemoteBookmarks = 32;

    private sealed record FormattedLocalBookmarkCache(string OriginNode, long Seq, long Hlc, string Formatted);

    private readonly Lock _remoteBookmarkLock = new();
    private (string OriginNode, long Hlc)[]? _confirmedRemoteBookmarks;
    private int _confirmedRemoteBookmarkCursor;
    private FormattedLocalBookmarkCache? _formattedLocalBookmark;

    internal string FormatLocalBookmark(string originNode, long seq, long hlc)
    {
        var cached = Volatile.Read(ref _formattedLocalBookmark);
        if (cached is not null
            && cached.Seq == seq
            && cached.Hlc == hlc
            && (ReferenceEquals(cached.OriginNode, originNode) || string.Equals(cached.OriginNode, originNode, StringComparison.Ordinal)))
        {
            return cached.Formatted;
        }

        var formatted = new CausalBookmark(originNode, seq, hlc).Format();
        Volatile.Write(ref _formattedLocalBookmark, new FormattedLocalBookmarkCache(originNode, seq, hlc, formatted));
        return formatted;
    }

    internal string? TryGetLatestFormattedLocalBookmark(string originNode)
    {
        if (!TryGetOriginWatermark(originNode, out var watermark) || watermark.MaxSeq <= 0)
        {
            return null;
        }

        return FormatLocalBookmark(originNode, watermark.MaxSeq, watermark.MaxHlc);
    }

    internal bool HasConfirmedRemoteBookmark(string originNode, long hlc)
    {
        if (hlc <= 0)
        {
            return false;
        }

        lock (_remoteBookmarkLock)
        {
            if (_confirmedRemoteBookmarks is not { } entries)
            {
                return false;
            }

            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry.Hlc == hlc
                    && entry.OriginNode is not null
                    && string.Equals(entry.OriginNode, originNode, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal void RememberConfirmedRemoteBookmark(string originNode, long hlc)
    {
        if (hlc <= 0)
        {
            return;
        }

        lock (_remoteBookmarkLock)
        {
            _confirmedRemoteBookmarks ??= new (string OriginNode, long Hlc)[MaxConfirmedRemoteBookmarks];
            for (var i = 0; i < _confirmedRemoteBookmarks.Length; i++)
            {
                var entry = _confirmedRemoteBookmarks[i];
                if (entry.Hlc == hlc
                    && entry.OriginNode is not null
                    && string.Equals(entry.OriginNode, originNode, StringComparison.Ordinal))
                {
                    return;
                }
            }

            _confirmedRemoteBookmarks[_confirmedRemoteBookmarkCursor] = (originNode, hlc);
            _confirmedRemoteBookmarkCursor = (_confirmedRemoteBookmarkCursor + 1) & (MaxConfirmedRemoteBookmarks - 1);
        }
    }

    internal void ClearConfirmedRemoteBookmarks()
    {
        Volatile.Write(ref _formattedLocalBookmark, null);
        lock (_remoteBookmarkLock)
        {
            if (_confirmedRemoteBookmarks is { } entries)
            {
                Array.Clear(entries);
                _confirmedRemoteBookmarkCursor = 0;
            }
        }
    }
}
