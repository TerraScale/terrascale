using System.Collections.Frozen;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;
using TerraScale.Docs.Pages.Models;
using TerraScale.Docs.Pages.Views;

namespace TerraScale.Docs.Pages.ViewModels;

public sealed class DocsIndex(IServiceScopeFactory scopes, ILoggerFactory loggerFactory)
{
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

    public async ValueTask<DocsSearchResult> SearchAsync(string? rawQuery, int maxResults = 12)
    {
        var query = rawQuery?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            return DocsSearchResult.None;
        }

        var snapshot = await GetSnapshotAsync();
        return snapshot.Search.Find(query.Length > DocsNav.SearchLimit ? query[..DocsNav.SearchLimit] : query, maxResults);
    }

    private static async Task<DocsIndexSnapshot> RenderAllAsync(IServiceScopeFactory scopes, ILoggerFactory loggerFactory)
    {
        var pages = await Task.WhenAll(DocsCatalog.All.Select(page => RenderOneAsync(scopes, loggerFactory, page)));
        var bySlug = pages.ToFrozenDictionary(static content => content.Page.Slug, StringComparer.Ordinal);
        return new DocsIndexSnapshot(new DocsSearch(pages), bySlug);
    }

    private static async Task<DocsPageContent> RenderOneAsync(IServiceScopeFactory scopes, ILoggerFactory loggerFactory, DocsPageEntry page)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, loggerFactory);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var bodyOutput = await renderer.RenderComponentAsync(page.ComponentType, ParameterView.Empty);
            var bodyHtml = bodyOutput.ToHtmlString();
            var (headings, text, parts) = DocsText.Extract(bodyHtml);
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
            return new DocsPageContent(page, headings, text, parts, bodyMarkup, articleHtml, tocHtml);
        });
    }

    private sealed record DocsIndexSnapshot(DocsSearch Search, FrozenDictionary<string, DocsPageContent> BySlug);
}
