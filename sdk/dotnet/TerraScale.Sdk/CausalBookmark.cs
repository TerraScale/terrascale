using System.Globalization;

namespace TerraScale.Sdk;

public readonly record struct CausalBookmark(string OriginNode, long Seq, long Hlc)
{
    public const string HeaderName = "X-TerraScale-Bookmark";

    public const string StatusHeaderName = "X-TerraScale-Bookmark-Status";

    public string Format() => string.Create(CultureInfo.InvariantCulture, $"{OriginNode}:{Seq}:{Hlc}");

    public override string ToString() => Format();

    public bool IsNewerThan(CausalBookmark other) => Hlc > other.Hlc || (Hlc == other.Hlc && Seq > other.Seq);

    public static bool TryParse(string? raw, out CausalBookmark bookmark)
    {
        bookmark = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        var text = raw.Trim();
        var hlcSeparator = text.LastIndexOf(':');
        if (hlcSeparator <= 0)
        {
            return false;
        }
        var seqSeparator = text.LastIndexOf(':', hlcSeparator - 1);
        if (seqSeparator <= 0)
        {
            return false;
        }
        var origin = text[..seqSeparator];
        if (string.IsNullOrWhiteSpace(origin)
            || !long.TryParse(text.AsSpan(seqSeparator + 1, hlcSeparator - seqSeparator - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
            || !long.TryParse(text.AsSpan(hlcSeparator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var hlc))
        {
            return false;
        }
        bookmark = new CausalBookmark(origin, seq, hlc);
        return true;
    }
}

internal sealed class BookmarkTracker
{
    private readonly Lock _gate = new();
    private CausalBookmark? _latest;

    public BookmarkTracker(string? initial) => Set(initial);

    public string? Current
    {
        get
        {
            lock (_gate)
            {
                return _latest?.Format();
            }
        }
    }

    public void Observe(string? raw)
    {
        if (!CausalBookmark.TryParse(raw, out var candidate))
        {
            return;
        }
        lock (_gate)
        {
            if (_latest is not { } latest || candidate.IsNewerThan(latest))
            {
                _latest = candidate;
            }
        }
    }

    public void Set(string? raw)
    {
        lock (_gate)
        {
            _latest = CausalBookmark.TryParse(raw, out var parsed) ? parsed : null;
        }
    }
}
