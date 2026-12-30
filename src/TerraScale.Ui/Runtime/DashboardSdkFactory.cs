namespace TerraScale.Ui.Runtime;

public sealed class DashboardSdkFactory(
    IHttpMessageHandlerFactory handlers,
    DashboardOptions options,
    DashboardBookmarkTarget target,
    TimeProvider? timeProvider = null)
{
    public const string HttpClientName = "TerraScale.Dashboard";
    public const string UploadHttpClientName = "TerraScale.Dashboard.Upload";
    public const string BookmarkQuery = "bookmark";

    public const string EmailFlowHeader = "X-TerraScale-Magic-Link-Flow";

    private const string ForwardedForHeader = "X-Forwarded-For";
    private const string AnonymousKey = "";

    private static readonly object ClientsKey = new();

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public DashboardOptions Options => options;

    public TerraScaleClient Anonymous(HttpContext context) => Resolve(context, AnonymousKey);

    public TerraScaleClient ForEmailFlow(HttpContext context, Guid flow)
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
        if (token is null)
        {
            headers[SignInClient.Header] = SignInClient.FromBrowser(context).Encode();
        }

        if (magicLinkFlow is { } flow)
        {
            headers[EmailFlowHeader] = flow.ToString("N");
        }

        if (context.Connection.RemoteIpAddress is { } address)
        {
            headers[ForwardedForHeader] = address.ToString();
        }

        if (FirstPaint.IsPainting(context))
        {
            headers[FirstPaint.RequestHeader] = "1";
        }

        var (bookmark, scope, stale) = DashboardBookmarks.Read(context, _timeProvider);
        var bookmarks = new DashboardBookmarks(handlers.CreateHandler(httpClientName), target, bookmark, scope, () => FirstPaint.NoteRefresh(context));
        var http = new HttpClient(bookmarks)
        {
            Timeout = httpClientName == UploadHttpClientName ? UiRegistration.UploadTimeout : UiRegistration.ApiTimeout,
        };
        context.Response.RegisterForDispose(http);
        var client = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = options.ApiBaseUri,
            HttpClient = http,
            Token = token,
            Bookmark = bookmark,
            DefaultHeaders = headers,
        });
        context.Response.RegisterForDispose(client);
        context.Response.OnStarting(() =>
        {
            bookmarks.Persist(context, bookmark, client.LastBookmark, client.LastBookmarkStatus, stale);
            return Task.CompletedTask;
        });
        return client;
    }
}
