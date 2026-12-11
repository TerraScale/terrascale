namespace TerraScale.Ui.Runtime;

public sealed class DashboardSdkFactory(IHttpClientFactory httpClientFactory, DashboardOptions options)
{
    public const string HttpClientName = "TerraScale.Dashboard";
    public const string UploadHttpClientName = "TerraScale.Dashboard.Upload";
    public const string BookmarkQuery = "bookmark";

    public const string MagicLinkFlowHeader = "X-TerraScale-Magic-Link-Flow";

    private const string ForwardedForHeader = "X-Forwarded-For";
    private const string AnonymousKey = "";
    private const int MaxBookmarkLength = 512;

    private static readonly object ClientsKey = new();

    public DashboardOptions Options => options;

    public TerraScaleClient Anonymous(HttpContext context) => Resolve(context, AnonymousKey);

    public TerraScaleClient ForMagicLink(HttpContext context, Guid flow)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Create(context, null, HttpClientName, flow);
    }

    public TerraScaleClient ForToken(HttpContext context, string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        return Resolve(context, token);
    }

    public TerraScaleClient ForSession(HttpContext context) =>
        SessionToken(context) is { } token ? Resolve(context, token) : Resolve(context, AnonymousKey);

    public TerraScaleClient ForUpload(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Create(context, SessionToken(context), UploadHttpClientName);
    }

    public static string? SessionToken(HttpContext context) => DashboardCookies.Read(context, DashboardCookies.Session);

    public static string? IncomingBookmark(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var fromQuery = context.Request.Query.TryGetValue(BookmarkQuery, out var values) && values.Count > 0 ? values[0] : null;
        var candidate = fromQuery is { Length: > 0 } ? fromQuery : DashboardCookies.Read(context, DashboardCookies.Bookmark);
        return IsValidBookmark(candidate) ? candidate : null;
    }

    private TerraScaleClient Resolve(HttpContext context, string token)
    {
        ArgumentNullException.ThrowIfNull(context);
        var clients = context.Items.TryGetValue(ClientsKey, out var existing) && existing is Dictionary<string, TerraScaleClient> cached
            ? cached
            : CreateCache(context);
        if (clients.TryGetValue(token, out var client))
        {
            return client;
        }

        client = Create(context, token.Length == 0 ? null : token, HttpClientName);
        clients[token] = client;
        return client;
    }

    private static Dictionary<string, TerraScaleClient> CreateCache(HttpContext context)
    {
        var clients = new Dictionary<string, TerraScaleClient>(StringComparer.Ordinal);
        context.Items[ClientsKey] = clients;
        return clients;
    }

    private TerraScaleClient Create(HttpContext context, string? token, string httpClientName, Guid? magicLinkFlow = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        headers[DashboardOptions.ConsoleHeader] = options.ConsoleSecret;
        if (magicLinkFlow is { } flow)
        {
            headers[MagicLinkFlowHeader] = flow.ToString("N");
        }

        if (context.Connection.RemoteIpAddress is { } address)
        {
            headers[ForwardedForHeader] = address.ToString();
        }

        var bookmark = IncomingBookmark(context);
        var client = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = options.ApiBaseUri,
            HttpClient = httpClientFactory.CreateClient(httpClientName),
            Token = token,
            Bookmark = bookmark,
            DefaultHeaders = headers,
        });
        context.Response.RegisterForDispose(client);
        context.Response.OnStarting(static state =>
        {
            var (httpContext, sdk, initial) = ((HttpContext, TerraScaleClient, string?))state;
            if (sdk.LastBookmark is { } latest && IsValidBookmark(latest) && !string.Equals(latest, initial, StringComparison.Ordinal))
            {
                DashboardCookies.SetBookmark(httpContext, latest);
            }

            return Task.CompletedTask;
        }, (context, client, bookmark));
        return client;
    }

    private static bool IsValidBookmark(string? value) =>
        value is { Length: > 0 and <= MaxBookmarkLength }
        && value.AsSpan().IndexOfAny('\r', '\n') < 0
        && value.All(static c => c is > ' ' and < (char)127);
}
