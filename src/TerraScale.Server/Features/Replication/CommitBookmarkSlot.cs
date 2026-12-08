using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class CommitBookmarkSlot
{
    private readonly Lock _gate = new();
    private string? _firstDatabase;
    private CausalBookmark _firstBookmark;
    private bool _hasFirst;
    private Dictionary<string, CausalBookmark>? _byDatabase;
    private CausalBookmark? _latest;

    public void Record(string databaseKey, CausalBookmark bookmark)
    {
        lock (_gate)
        {
            _latest = bookmark;
            if (!_hasFirst)
            {
                _firstDatabase = databaseKey;
                _firstBookmark = bookmark;
                _hasFirst = true;
                return;
            }

            if (_byDatabase is null)
            {
                if (string.Equals(_firstDatabase, databaseKey, StringComparison.Ordinal))
                {
                    _firstBookmark = bookmark;
                    return;
                }

                _byDatabase = new Dictionary<string, CausalBookmark>(StringComparer.Ordinal)
                {
                    [_firstDatabase!] = _firstBookmark,
                    [databaseKey] = bookmark,
                };
                return;
            }

            _byDatabase[databaseKey] = bookmark;
        }
    }

    public CausalBookmark? Resolve(string databaseKey)
    {
        lock (_gate)
        {
            if (_byDatabase is not null)
            {
                if (_byDatabase.TryGetValue(databaseKey, out var bookmark))
                {
                    return bookmark;
                }
            }
            else if (_hasFirst && string.Equals(_firstDatabase, databaseKey, StringComparison.Ordinal))
            {
                return _firstBookmark;
            }

            return string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal) ? _latest : null;
        }
    }

    public CausalBookmark? ResolveForResponse(string databaseKey, int statusCode) =>
        statusCode is >= 200 and < 300 ? Resolve(databaseKey) : null;
}
