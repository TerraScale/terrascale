using TerraScale.Docs.Pages.Models;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

public static class DocsNav
{
    public const string SlugSignal = "_docsSlug";
    public const string NavSignal = "_docsNav";
    public const string SearchOpenSignal = "_docsSearch";
    public const string LoadingSignal = "_docsLoading";
    public const string QuerySignal = "_docsQuery";
    public const string SearchFailedSignal = "_docsSearchFailed";
    public const int SearchLimit = 128;
    public const string TitleSignal = "_docsTitle";
    public const string FocusSignal = "_docsFocusTick";
    public const string ArticleId = "docs-article";
    public const string ArticleSelector = "#docs-article";
    public const string TocId = "docs-toc";
    public const string TocSelector = "#docs-toc";
    public const string SearchInputId = "docs-search-input";
    public const string SearchResultsId = "docs-search-results";
    public const string SearchResultsSelector = "#docs-search-results";
    public const string NavigateRoute = "/_/docs/navigate";
    public const string NavigateQuery = "to";
    public const string SearchRoute = "/_/docs/search";
    public const string SearchQuery = "q";

    private const string Controller = "(window.__tsDocsNav && window.__tsDocsNav.abort(), window.__tsDocsNav = new AbortController())";
    private const string SearchController = "(window.__tsDocsSearch && window.__tsDocsSearch.abort(), window.__tsDocsSearch = new AbortController())";

    private const string ResetSearch = $"window.__tsDocsSearch?.abort(), ${QuerySignal} = '', ${SearchFailedSignal} = false, ${SearchOpenSignal} = false";

    public const string LinkAttr = "data-docs-nav";

    public static readonly string Link =
        $"{DashboardNav.PlainClick} && (evt.preventDefault(), el.closest('details')?.removeAttribute('open'), ${NavSignal} = false, {ResetSearch}, ${LoadingSignal} = true, history.pushState(null, '', el.getAttribute('href')), {NavigateTo("el.getAttribute('href')")})";

    public static readonly string DelegatedLink =
        $"const a = evt.target?.closest?.('a[{LinkAttr}]');"
        + $" if (!a || evt.defaultPrevented || evt.button !== 0 || evt.metaKey || evt.ctrlKey || evt.shiftKey || evt.altKey || a.hasAttribute('download') || (a.target && a.target !== '_self')) return;"
        + $" const href = a.getAttribute('href');"
        + $" if (!href) return;"
        + $" evt.preventDefault();"
        + $" a.closest('details')?.removeAttribute('open');"
        + $" ${NavSignal} = false;"
        + $" {ResetSearch};"
        + $" ${LoadingSignal} = true;"
        + $" history.pushState(null, '', href);"
        + $" {NavigateTo("href")};";

    public static readonly string PopState =
        $"((location.pathname === '{DashboardUrls.Docs}' || location.pathname.startsWith('{DashboardUrls.Docs}/')) && location.pathname.replace(/^\\/docs\\/?/, '').replace(/\\/$/, '') !== ${SlugSignal}) && ({ResetSearch}, ${LoadingSignal} = true, {NavigateTo("location.pathname + location.hash")})";

    public static readonly string FetchError =
        $"(evt.detail.type === 'error' || evt.detail.type === 'retries-failed') && (evt.detail.el?.id === '{SearchInputId}'"
        + $" ? ${SearchFailedSignal} = true"
        + $" : ${LoadingSignal} && (${LoadingSignal} = false, history.replaceState(null, '', ${SlugSignal} && ${SlugSignal} !== '__missing__' ? '{DashboardUrls.Docs}/' + ${SlugSignal} : '{DashboardUrls.Docs}')))";

    public static readonly string OpenSearch =
        $"${NavSignal} = false, ${SearchOpenSignal} = true, ${FocusSignal} = ${FocusSignal} + 1";

    public static readonly string ShowGuides =
        $"window.__tsDocsSearch?.abort(), ${QuerySignal} = '', ${SearchFailedSignal} = false, ${FocusSignal} = ${FocusSignal} + 1";

    public static readonly string CloseSearch =
        $"${NavSignal} = false, {ResetSearch}";

    public static readonly string FocusSearchEffect =
        $"${FocusSignal} > 0 && requestAnimationFrame(() => document.getElementById({DashboardJson.JsString(SearchInputId)})?.focus())";

    public static readonly string Search =
        $"${SearchFailedSignal} = false, ${QuerySignal}.trim() ? @get({DashboardJson.JsString($"{SearchRoute}?{SearchQuery}=")} + encodeURIComponent(${QuerySignal}.trim()), {{requestCancellation: {SearchController}, retryMaxCount: 1}}) : window.__tsDocsSearch?.abort()";

    public static readonly string ClearSearch =
        $"evt.key === 'Escape' ? (evt.preventDefault(), {ResetSearch}, ${NavSignal} = false, el.blur()) : window.__tsDocsSearchKey?.(evt)";

    public static readonly string KeyboardShortcut =
        $"(evt.key === 'Escape' && (${SearchOpenSignal} || ${NavSignal})) ? (evt.preventDefault(), ${NavSignal} = false, {ResetSearch}) : ((((evt.metaKey || evt.ctrlKey) && evt.key.toLowerCase() === 'k') || (evt.key === '/' && !evt.metaKey && !evt.ctrlKey && !evt.altKey && !document.activeElement?.isContentEditable && !['INPUT', 'TEXTAREA', 'SELECT'].includes(document.activeElement?.tagName || ''))) && (evt.preventDefault(), {OpenSearch}))";

    public static string IsSlug(string slug) => $"${SlugSignal} === {DashboardJson.JsString(slug)}";

    public static string IsAnySlug(params string[] slugs) =>
        string.Join(" || ", slugs.Select(IsSlug));

    public static DocsTarget ParseTarget(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new(string.Empty, string.Empty);
        }

        var trimmed = raw.Trim();
        var hash = string.Empty;
        var hashIndex = trimmed.IndexOf('#', StringComparison.Ordinal);
        if (hashIndex >= 0)
        {
            hash = SanitizeHash(trimmed[(hashIndex + 1)..]);
            trimmed = trimmed[..hashIndex];
        }

        var queryIndex = trimmed.IndexOf('?', StringComparison.Ordinal);
        if (queryIndex >= 0)
        {
            trimmed = trimmed[..queryIndex];
        }

        if (trimmed.StartsWith(DashboardUrls.Docs, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[DashboardUrls.Docs.Length..];
        }

        var slug = trimmed.Trim('/');
        return new(slug, hash);
    }

    private static string SanitizeHash(string value)
    {
        if (value.Length is 0 or > 128)
        {
            return string.Empty;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
            {
                return string.Empty;
            }
        }

        return value;
    }

    private static string NavigateTo(string targetExpression) =>
        $"@get({DashboardJson.JsString($"{NavigateRoute}?{NavigateQuery}=")} + encodeURIComponent({targetExpression}), {{requestCancellation: {Controller}, retryMaxCount: 2}})";
}
