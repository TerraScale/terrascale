using TerraScale.Engine.Replication;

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
            return _byDatabase.TryGetValue(databaseKey, out var bookmark) ? bookmark : _latest;
        }
    }
}
