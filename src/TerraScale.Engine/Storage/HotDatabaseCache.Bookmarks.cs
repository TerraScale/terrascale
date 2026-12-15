namespace TerraScale.Engine.Storage;

public sealed partial class DbLeaseSlot
{
    private const int MaxConfirmedRemoteBookmarks = 32;

    private readonly Lock _remoteBookmarkLock = new();
    private (string OriginNode, long Hlc)[]? _confirmedRemoteBookmarks;
    private int _confirmedRemoteBookmarkCursor;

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
