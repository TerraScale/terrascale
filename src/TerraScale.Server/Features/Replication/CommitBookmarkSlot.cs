using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed class CommitBookmarkSlot
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CausalBookmark> _byDatabase = new(StringComparer.Ordinal);
    private CausalBookmark? _latest;

    public void Record(string databaseKey, CausalBookmark bookmark)
    {
        lock (_gate)
        {
            _byDatabase[databaseKey] = bookmark;
            _latest = bookmark;
        }
    }

    public CausalBookmark? Resolve(string databaseKey)
    {
        lock (_gate)
        {
            if (_byDatabase.TryGetValue(databaseKey, out var bookmark))
            {
                return bookmark;
            }

            return string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal) ? _latest : null;
        }
    }

    public CausalBookmark? ResolveForResponse(string databaseKey, int statusCode) =>
        statusCode is >= 200 and < 300 ? Resolve(databaseKey) : null;
}
