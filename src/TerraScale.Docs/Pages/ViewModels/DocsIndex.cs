using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;
using TerraScale.Docs.Pages.Models;

namespace TerraScale.Docs.Pages.ViewModels;

public sealed class DocsIndex(IServiceScopeFactory scopes, ILoggerFactory loggerFactory)
{
    private const int MaxSearchTerms = 6;
    private const int HeadingScore = 80;

    private readonly Lock _gate = new();
    private Task<IReadOnlyList<DocsPageContent>>? _pages;

    private Task<IReadOnlyList<DocsPageContent>> GetPagesAsync()
    {
        lock (_gate)
        {
            if (_pages is null || _pages.IsFaulted || _pages.IsCanceled)
            {
                _pages = RenderAllAsync(scopes, loggerFactory);
            }

            return _pages;
        }
    }

    public async ValueTask<IReadOnlyList<DocsHeading>> HeadingsAsync(DocsPageEntry page)
    {
        ArgumentNullException.ThrowIfNull(page);
        foreach (var content in await GetPagesAsync())
        {
            if (string.Equals(content.Page.Slug, page.Slug, StringComparison.Ordinal))
            {
                return content.Headings;
            }
        }

        return [];
    }

    public async ValueTask<IReadOnlyList<DocsSearchHit>> SearchAsync(string? rawQuery, int maxResults = 12)
    {
        var terms = Terms(rawQuery);
        if (terms.Length == 0)
        {
            return [];
        }

        var scored = new List<(int Score, DocsSearchHit Hit)>();
        foreach (var content in await GetPagesAsync())
        {
            var page = content.Page;
            var pageScore = ScorePage(content, terms);
            if (pageScore > 0)
            {
                scored.Add((pageScore, new DocsSearchHit(page.Title, page.Section, page.Href, ExtractSnippet(content, terms))));
            }

            foreach (var heading in content.Headings)
            {
                if (MatchesAll(heading.Text, terms))
                {
                    scored.Add((HeadingScore, new DocsSearchHit(heading.Text, $"{page.Title} · {page.Section}", $"{page.Href}#{heading.Id}", page.Summary)));
                }
            }
        }

        return scored
            .OrderByDescending(static entry => entry.Score)
            .ThenBy(static entry => entry.Hit.Title, StringComparer.Ordinal)
            .Take(maxResults)
            .Select(static entry => entry.Hit)
            .ToArray();
    }

    private static async Task<IReadOnlyList<DocsPageContent>> RenderAllAsync(IServiceScopeFactory scopes, ILoggerFactory loggerFactory) =>
        await Task.WhenAll(DocsCatalog.All.Select(page => RenderOneAsync(scopes, loggerFactory, page)));

    private static async Task<DocsPageContent> RenderOneAsync(IServiceScopeFactory scopes, ILoggerFactory loggerFactory, DocsPageEntry page)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, loggerFactory);
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync(page.ComponentType, ParameterView.Empty);
            return output.ToHtmlString();
        });
        var (headings, text) = DocsText.Extract(html);
        return new DocsPageContent(page, headings, text);
    }

    private static string[] Terms(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return [];
        }

        var trimmed = rawQuery.Trim();
        if (trimmed.Length > DocsNav.SearchLimit)
        {
            trimmed = trimmed[..DocsNav.SearchLimit];
        }

        var unique = new List<string>(MaxSearchTerms);
        foreach (var candidate in trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (unique.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            unique.Add(candidate);
            if (unique.Count == MaxSearchTerms)
            {
                break;
            }
        }

        return unique.ToArray();
    }

    private static int ScorePage(DocsPageContent content, string[] terms)
    {
        var score = 0;
        if (MatchesAll(content.Page.Title, terms))
        {
            score += 100;
        }

        if (MatchesAll(content.Page.Section, terms))
        {
            score += 40;
        }

        if (MatchesAll(content.Text, terms))
        {
            score += 20;
        }

        return score;
    }

    private static bool MatchesAll(string haystack, string[] terms)
    {
        foreach (var term in terms)
        {
            if (!haystack.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string ExtractSnippet(DocsPageContent content, string[] terms)
    {
        var text = content.Text;
        var index = text.IndexOf(terms[0], StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return content.Page.Summary;
        }

        var start = Math.Max(0, index - 36);
        var length = Math.Min(110, text.Length - start);
        var slice = text.Substring(start, length).Trim();
        var prefix = start > 0 ? "…" : string.Empty;
        var suffix = start + length < text.Length ? "…" : string.Empty;
        return prefix + slice + suffix;
    }
}
