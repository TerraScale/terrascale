using TerraScale.Docs.Pages.Models;

namespace TerraScale.Docs.Pages.ViewModels;

public sealed class DocsSearch
{
    private const double SynonymQuality = 0.6;
    private const double PrefixQuality = 0.7;
    private const double NearMissQuality = 0.6;
    private const double SdkPageWeight = 0.45;
    private const int MaxHitsPerPage = 4;
    private static readonly char[] SnippetEdges = [' ', '·', '.', ',', ';', ':'];
    private const int LeadLength = 36;
    private const int SnippetLength = 120;

    private readonly List<Entry> _entries;
    private readonly Dictionary<string, int> _spread = new(StringComparer.Ordinal);
    private readonly HashSet<string> _correctable = new(StringComparer.Ordinal);

    public DocsSearch(IReadOnlyList<DocsPageContent> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var entries = new List<Entry>();
        foreach (var content in pages)
        {
            var page = content.Page;
            var title = Stems(page.Title);
            var about = Stems($"{page.Description} {page.Section}");
            var isSdk = page.Slug.StartsWith("sdk-", StringComparison.Ordinal);
            foreach (var part in content.Parts)
            {
                var body = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var word in DocsWords.Split(part.Text))
                {
                    var stem = DocsWords.Stem(word);
                    body[stem] = body.GetValueOrDefault(stem) + 1;
                }

                var heading = part.Heading is { } head ? Stems(head.Text) : [];
                entries.Add(new Entry(content, part, title, about, heading, body, isSdk));
                _correctable.UnionWith(heading);
                foreach (var stem in body.Keys.Concat(heading).Distinct(StringComparer.Ordinal))
                {
                    _spread[stem] = _spread.GetValueOrDefault(stem) + 1;
                }
            }

            _correctable.UnionWith(title);
            _correctable.UnionWith(about);
        }

        _correctable.UnionWith(_spread.Where(static pair => pair.Value >= 3).Select(static pair => pair.Key));
        _entries = entries;
    }

    public DocsSearchResult Find(string query, int maxResults)
    {
        ArgumentNullException.ThrowIfNull(query);
        var terms = DocsWords.QueryTerms(query).Select(Expand).ToArray();
        if (terms.Length == 0)
        {
            return DocsSearchResult.None;
        }

        var perPage = new Dictionary<string, int>(StringComparer.Ordinal);
        var hits = new List<DocsSearchHit>(maxResults);
        foreach (var (entry, _) in _entries
            .Select(entry => (Entry: entry, Score: Score(entry, terms)))
            .Where(static scored => scored.Score > 0d)
            .OrderByDescending(static scored => scored.Score)
            .ThenBy(static scored => scored.Entry.Content.Page.Title, StringComparer.Ordinal))
        {
            var page = entry.Content.Page;
            var shown = perPage.GetValueOrDefault(page.Slug);
            if (shown >= MaxHitsPerPage)
            {
                continue;
            }

            perPage[page.Slug] = shown + 1;
            hits.Add(ToHit(entry, terms));
            if (hits.Count == maxResults)
            {
                break;
            }
        }

        var words = terms.SelectMany(static term => term.Words.Where(static word => word.Value >= SynonymQuality).Select(static word => word.Key)).Distinct(StringComparer.Ordinal).ToArray();
        var corrected = hits.Count > 0 && terms.Any(static term => term.Corrected is not null)
            ? string.Join(' ', terms.Select(static term => term.Corrected ?? term.Typed))
            : null;
        return new DocsSearchResult(hits, words, corrected);
    }

    private Term Expand(string typed)
    {
        var words = new Dictionary<string, double>(StringComparer.Ordinal);
        string? corrected = null;
        var source = typed;
        if (_spread.ContainsKey(typed) || _correctable.Contains(typed))
        {
            words[typed] = 1d;
        }

        if (typed.Length >= 3)
        {
            foreach (var word in _spread.Keys.Where(word => word.Length > typed.Length && word.StartsWith(typed, StringComparison.Ordinal)))
            {
                words.TryAdd(word, PrefixQuality);
            }
        }

        if (words.Count == 0 && DocsWords.SynonymsOf(typed).Length == 0)
        {
            foreach (var word in _correctable.Where(word => DocsWords.IsNearMiss(typed, word)).OrderByDescending(word => _spread.GetValueOrDefault(word)).ThenBy(static word => word, StringComparer.Ordinal).Take(3))
            {
                words[word] = NearMissQuality;
                corrected ??= word;
            }

            source = corrected ?? typed;
        }

        foreach (var synonym in DocsWords.SynonymsOf(source))
        {
            words.TryAdd(synonym, SynonymQuality);
        }

        return new Term(typed, corrected, words);
    }

    private double Score(Entry entry, Term[] terms)
    {
        var total = 0d;
        var matched = 0;
        foreach (var term in terms)
        {
            var best = 0d;
            foreach (var (word, quality) in term.Words)
            {
                var inTitle = entry.Title.Contains(word);
                var value = 0d;
                if (inTitle)
                {
                    value += entry.Part.Heading is null ? 12d : 3d;
                }

                if (entry.Heading.Contains(word))
                {
                    value += 5d + 8d / entry.Heading.Count;
                }

                if (entry.About.Contains(word))
                {
                    value += entry.Part.Heading is null ? 3d : 0.5d;
                }

                if (entry.Body.TryGetValue(word, out var count))
                {
                    value += 1d + Math.Min(3d, Math.Log2(count));
                }

                if (value == 0d)
                {
                    continue;
                }

                var rarity = 1d + Math.Log((_entries.Count + 1d) / (_spread.GetValueOrDefault(word) + 1d)) / 4d;
                var weight = entry.IsSdk && !inTitle ? SdkPageWeight : 1d;
                best = Math.Max(best, value * quality * rarity * weight);
            }

            if (best > 0d)
            {
                matched++;
                total += best;
            }
        }

        var covered = (double)matched / terms.Length;
        return terms.Length > 1 && covered < 0.5d ? 0d : total * covered * covered;
    }

    private static DocsSearchHit ToHit(Entry entry, Term[] terms)
    {
        var page = entry.Content.Page;
        var words = terms.SelectMany(static term => term.Words.Where(static word => word.Value >= SynonymQuality).Select(static word => word.Key)).ToArray();
        return entry.Part.Heading is { } heading
            ? new DocsSearchHit(heading.Text, $"{page.Title} · {page.Section}", $"{page.Href}#{heading.Id}", Snippet(entry.Part.Prose, words, page.Summary))
            : new DocsSearchHit(page.Title, page.Section, page.Href, page.Summary);
    }

    private static string Snippet(string text, string[] words, string fallback)
    {
        if (text.Length <= SnippetLength)
        {
            return text.Length == 0 ? fallback : text;
        }

        var index = DocsWords.Ranges(text)
            .Where(range => words.Contains(DocsWords.Stem(text[range].ToLowerInvariant()), StringComparer.Ordinal))
            .Select(static range => range.Start.Value)
            .FirstOrDefault();
        var start = index <= LeadLength ? 0 : text.LastIndexOf(' ', index - LeadLength) + 1;
        if (text.Length - start <= SnippetLength)
        {
            return (start > 0 ? "…" : string.Empty) + text[start..].TrimStart(SnippetEdges);
        }

        var end = text.LastIndexOf(' ', start + SnippetLength);
        return (start > 0 ? "…" : string.Empty) + text[start..(end > index ? end : start + SnippetLength)].Trim(SnippetEdges) + "…";
    }

    private static HashSet<string> Stems(string text) => DocsWords.Split(text).Select(DocsWords.Stem).ToHashSet(StringComparer.Ordinal);

    private sealed record Entry(DocsPageContent Content, DocsPart Part, HashSet<string> Title, HashSet<string> About, HashSet<string> Heading, Dictionary<string, int> Body, bool IsSdk);

    private sealed record Term(string Typed, string? Corrected, Dictionary<string, double> Words);
}
