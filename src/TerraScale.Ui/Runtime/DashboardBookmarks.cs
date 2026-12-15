using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Ui.Runtime;

public delegate string DashboardBookmarkTarget(PathString path);

internal sealed class DashboardBookmarks(
    HttpMessageHandler inner,
    DashboardBookmarkTarget target,
    string? initial,
    string? initialScope) : DelegatingHandler(inner)
{
    private const int ScopeLength = 32;
    private static readonly SearchValues<char> ScopeDigits = SearchValues.Create("0123456789ABCDEF");
    private readonly Lock _gate = new();
    private string? _bookmark = initial;
    private string? _scope = initialScope;

    internal static (string? Bookmark, string? Scope) Read(HttpContext context)
    {
        if (context.Request.Query[DashboardSdkFactory.BookmarkQuery].FirstOrDefault() is { Length: > 0 } query)
        {
            return IsValid(query) ? (query, null) : default;
        }

        var cookie = DashboardCookies.Read(context, DashboardCookies.Bookmark);
        if (cookie is null || cookie.Length <= ScopeLength || cookie[ScopeLength] != '|'
            || cookie.AsSpan(0, ScopeLength).ContainsAnyExcept(ScopeDigits))
        {
            return default;
        }

        var raw = cookie[(ScopeLength + 1)..];
        return IsValid(raw) && CausalBookmark.TryParse(raw, out _) ? (raw, cookie[..ScopeLength]) : default;
    }

    internal void Persist(HttpContext context, string? original, string? latest)
    {
        if (latest is null || latest == original || !IsValid(latest))
        {
            return;
        }

        lock (_gate)
        {
            if (_bookmark == latest && _scope is not null)
            {
                DashboardCookies.SetBookmark(context, $"{_scope}|{latest}");
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = PathString.FromUriComponent(request.RequestUri!);
        if (request.Headers.TryGetValues(CausalBookmark.HeaderName, out var values))
        {
            var current = values.FirstOrDefault();
            var scope = Scope(path);
            lock (_gate)
            {
                if (_scope is not null && (_scope != scope || current != _bookmark))
                {
                    request.Headers.Remove(CausalBookmark.HeaderName);
                    if (scope == _scope)
                    {
                        request.Headers.TryAddWithoutValidation(CausalBookmark.HeaderName, _bookmark);
                    }
                }
            }
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.TryGetValues(CausalBookmark.HeaderName, out var returned)
            && returned.FirstOrDefault() is { } raw && CausalBookmark.TryParse(raw, out var next))
        {
            lock (_gate)
            {
                if (!CausalBookmark.TryParse(_bookmark, out var prior) || next.IsNewerThan(prior))
                {
                    _bookmark = raw;
                    _scope = Scope(path);
                }
            }
        }

        return response;
    }

    private string Scope(PathString path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target(path))).AsSpan(0, ScopeLength / 2));

    private static bool IsValid(string value) =>
        value.Length is > 0 and <= 512 && value.All(static c => c is > ' ' and < (char)127);
}
