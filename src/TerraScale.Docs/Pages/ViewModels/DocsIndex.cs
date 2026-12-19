using System.Collections.Frozen;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;
using TerraScale.Docs.Pages.Models;
using TerraScale.Docs.Pages.Views;

namespace TerraScale.Docs.Pages.ViewModels;

public sealed class DocsIndex(IServiceScopeFactory scopes, ILoggerFactory loggerFactory)
{
    private const int MaxSearchTerms = 6;
    private const int HeadingScore = 80;

    private readonly Lock _gate = new();
    private Task<DocsIndexSnapshot>? _snapshot;

    public void WarmUp()
    {
        var task = GetSnapshotAsync();
        if (!task.IsCompleted)
        {
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private Task<DocsIndexSnapshot> GetSnapshotAsync()
    {
        lock (_gate)
        {
            if (_snapshot is null || _snapshot.IsFaulted || _snapshot.IsCanceled)
            {
                _snapshot = RenderAllAsync(scopes, loggerFactory);
            }

            return _snapshot;
        }
    }

    public async ValueTask<DocsPageContent?> GetAsync(DocsPageEntry page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var snapshot = await GetSnapshotAsync();
        return snapshot.BySlug.TryGetValue(page.Slug, out var content) ? content : null;
    }

    public async ValueTask<IReadOnlyList<DocsHeading>> HeadingsAsync(DocsPageEntry page)
    {
        var content = await GetAsync(page);
        return content?.Headings ?? [];
    }

    public async ValueTask<IReadOnlyList<DocsSearchHit>> SearchAsync(string? rawQuery, int maxResults = 12)
    {
        var terms = Terms(rawQuery);
        if (terms.Length == 0)
        {
            return [];
        }

        var snapshot = await GetSnapshotAsync();
        var scored = new List<(int Score, DocsSearchHit Hit)>();
        foreach (var content in snapshot.Pages)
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

    private static async Task<DocsIndexSnapshot> RenderAllAsync(IServiceScopeFactory scopes, ILoggerFactory loggerFactory)
    {
        var pages = await Task.WhenAll(DocsCatalog.All.Select(page => RenderOneAsync(scopes, loggerFactory, page)));
        var bySlug = pages.ToFrozenDictionary(static content => content.Page.Slug, StringComparer.Ordinal);
        return new DocsIndexSnapshot(pages, bySlug);
    }

    private static async Task<DocsPageContent> RenderOneAsync(IServiceScopeFactory scopes, ILoggerFactory loggerFactory, DocsPageEntry page)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, loggerFactory);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var bodyOutput = await renderer.RenderComponentAsync(page.ComponentType, ParameterView.Empty);
            var bodyHtml = bodyOutput.ToHtmlString();
            var (headings, text) = DocsText.Extract(bodyHtml);
            var (previous, next) = DocsCatalog.Adjacent(page.Slug);
            var bodyMarkup = new MarkupString(bodyHtml);
            var articleParams = ParameterView.FromDictionary(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(DocsArticle.Page)] = page,
                [nameof(DocsArticle.BodyHtml)] = bodyMarkup,
                [nameof(DocsArticle.Previous)] = previous,
                [nameof(DocsArticle.Next)] = next,
            });
            var articleHtml = (await renderer.RenderComponentAsync<DocsArticle>(articleParams)).ToHtmlString();
            var tocParams = ParameterView.FromDictionary(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(DocsToc.Headings)] = headings,
            });
            var tocHtml = (await renderer.RenderComponentAsync<DocsToc>(tocParams)).ToHtmlString();
            return new DocsPageContent(page, headings, text, bodyMarkup, articleHtml, tocHtml);
        });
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
        var index = -1;
        foreach (var term in terms)
        {
            var found = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (found >= 0 && (index < 0 || found < index))
            {
                index = found;
            }
        }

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

    private sealed record DocsIndexSnapshot(IReadOnlyList<DocsPageContent> Pages, FrozenDictionary<string, DocsPageContent> BySlug);
}
