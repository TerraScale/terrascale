using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Ui.Runtime;

public delegate string DashboardBookmarkTarget(PathString path);

internal sealed class DashboardBookmarks(
    HttpMessageHandler inner,
    DashboardBookmarkTarget target,
    string? initial,
    string? initialScope,
    Action noteRefresh) : DelegatingHandler(inner)
{
    private const int ScopeLength = 32;
    private const long MinRealHlcMs = 1_000_000_000_000L;
    private static readonly SearchValues<char> ScopeDigits = SearchValues.Create("0123456789ABCDEF");
    private readonly Lock _gate = new();
    private readonly bool _fromCookie = initialScope is not null;
    private string? _bookmark = initial;
    private string? _scope = initialScope;

    internal static (string? Bookmark, string? Scope, bool Stale) Read(HttpContext context, TimeProvider clock)
    {
        if (context.Request.Query[DashboardSdkFactory.BookmarkQuery].FirstOrDefault() is { Length: > 0 } query)
        {
            return IsValid(query) ? (query, null, false) : default;
        }

        var cookie = DashboardCookies.Read(context, DashboardCookies.Bookmark);
        if (cookie is null)
        {
            return default;
        }

        if (cookie.Length <= ScopeLength || cookie[ScopeLength] != '|'
            || cookie.AsSpan(0, ScopeLength).ContainsAnyExcept(ScopeDigits))
        {
            return (null, null, true);
        }

        var raw = cookie[(ScopeLength + 1)..];
        if (!IsValid(raw) || !CausalBookmark.TryParse(raw, out var parsed))
        {
            return (null, null, true);
        }

        var physicalMs = parsed.Hlc >> 16;
        if (physicalMs >= MinRealHlcMs)
        {
            var ageMs = clock.GetUtcNow().ToUnixTimeMilliseconds() - physicalMs;
            if (ageMs > (long)DashboardCookies.BookmarkLifetime.TotalMilliseconds)
            {
                return (null, null, true);
            }
        }

        return (raw, cookie[..ScopeLength], false);
    }

    internal void Persist(HttpContext context, string? original, string? latest, string? lastStatus, bool stale)
    {
        if (latest is not null && latest != original && IsValid(latest))
        {
            lock (_gate)
            {
                if (_bookmark == latest && _scope is not null)
                {
                    DashboardCookies.SetBookmark(context, $"{_scope}|{latest}");
                    return;
                }
            }
        }

        if (stale || (original is not null && _fromCookie && string.Equals(lastStatus, "timeout", StringComparison.OrdinalIgnoreCase)))
        {
            DashboardCookies.ClearBookmark(context);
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
        if (response.Headers.Contains(FirstPaint.RefreshHeader))
        {
            noteRefresh();
        }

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

    internal static string ScopeOf(string database) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(database)).AsSpan(0, ScopeLength / 2));

    private string Scope(PathString path) => ScopeOf(target(path));

    private static bool IsValid(string value) =>
        value.Length is > 0 and <= 512 && value.All(static c => c is > ' ' and < (char)127);
}
