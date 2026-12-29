using System.Net;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed class TerraScaleClientOptions
{
    public required Uri BaseUrl { get; init; }

    public Uri? FilesBaseUrl { get; init; }

    public IReadOnlyDictionary<string, Uri>? RegionUrls { get; init; }

    public string? Token { get; init; }

    public string? ApiKey { get; init; }

    public TerraScaleTokenProvider? TokenProvider { get; init; }

    public HttpClient? HttpClient { get; init; }

    public HttpMessageHandler? HttpMessageHandler { get; init; }

    public bool DisposeHandler { get; init; }

    public IReadOnlyDictionary<string, string>? DefaultHeaders { get; init; }

    public string? Bookmark { get; init; }

    public bool ForwardBookmarks { get; init; } = true;

    public TimeSpan BookmarkTtl { get; init; } = CausalBookmark.DefaultForwardTtl;

    public TimeSpan Timeout { get; init; } = SdkPolicy.DefaultTimeout;

    public int MaxAttempts { get; init; } = SdkPolicy.DefaultMaxAttempts;

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan NoProgressTimeout { get; init; } = SdkPolicy.DefaultNoProgressTimeout;

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public IJsonTypeInfoResolver? TypeInfoResolver { get; init; }

    public bool AutoBatch { get; init; } = true;
}

public sealed record TerraScaleRequestOptions
{
    public int? MaxAttempts { get; init; }

    public TimeSpan? Timeout { get; init; }

    public TimeSpan? NoProgressTimeout { get; init; }
}

public sealed class TerraScaleClient : IDisposable
{
    public static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(2);

    private readonly SdkHttpLease _lease;
    private readonly SdkTransport _transport;
    private int _disposed;

    public TerraScaleClient(TerraScaleClientOptions options)
        : this(CreateTransportFactory(options), CreateLease(options))
    {
    }

    public TerraScaleClient(Uri baseUrl, string? token = null)
        : this(new TerraScaleClientOptions { BaseUrl = baseUrl, Token = token })
    {
    }

    public TerraScaleClient(Uri baseUrl, HttpClient httpClient, string? token = null)
        : this(new TerraScaleClientOptions { BaseUrl = baseUrl, HttpClient = httpClient, Token = token })
    {
    }

    public TerraScaleClient(Uri baseUrl, HttpMessageHandler handler, string? token = null, bool disposeHandler = false)
        : this(new TerraScaleClientOptions { BaseUrl = baseUrl, HttpMessageHandler = handler, Token = token, DisposeHandler = disposeHandler })
    {
    }

    private TerraScaleClient(Func<HttpClient, QueueBatcherPool, SdkTransport> transportFactory, SdkHttpLease lease)
        : this(lease, transportFactory(lease.HttpClient, lease.QueueBatchers))
    {
    }

    private TerraScaleClient(SdkHttpLease lease, SdkTransport transport)
    {
        _lease = lease;
        _transport = transport;
        Discovery = new DiscoveryClient(transport);
        Auth = new AuthClient(transport);
        Projects = new ProjectsClient(transport);
        Apps = new AppsClient(transport);
        Functions = new FunctionsClient(transport);
        OAuthClients = new OAuthClientsClient(transport);
        Billing = new BillingClient(transport);
        Analytics = new AnalyticsClient(transport);
        Databases = new DatabasesClient(transport);
    }

    public Uri BaseUrl => _transport.BaseAddress;

    public Uri FilesBaseUrl => _transport.FilesBaseAddress;

    public string? Token => _transport.Session.Token;

    public string? LastBookmark => _transport.Session.Bookmarks.Current;

    public string? LastBookmarkStatus => _transport.Session.Bookmarks.LastStatus;

    public IReadOnlyList<KeyValuePair<string, string>> DefaultHeaders => _transport.Session.Headers;

    public DiscoveryClient Discovery { get; }

    public AuthClient Auth { get; }

    public ProjectsClient Projects { get; }

    public AppsClient Apps { get; }

    public FunctionsClient Functions { get; }

    public OAuthClientsClient OAuthClients { get; }

    public BillingClient Billing { get; }

    public AnalyticsClient Analytics { get; }

    public DatabasesClient Databases { get; }

    public DatabaseClient Database(string projectId, string database)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentException.ThrowIfNullOrEmpty(database);
        ThrowIfDisposed();
        return new DatabaseClient(_transport, projectId, database);
    }

    public DatabaseClient Database(string database)
    {
        ArgumentException.ThrowIfNullOrEmpty(database);
        ThrowIfDisposed();
        return new DatabaseClient(_transport, null, database);
    }

    public DatabaseClient Database(DatabaseInfo database)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrEmpty(database.Name);
        ThrowIfDisposed();
        return new DatabaseClient(_transport, database.ProjectId, database.Name);
    }

    public UserPoolsClient UserPools(string projectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ThrowIfDisposed();
        return new UserPoolsClient(_transport, projectId);
    }

    public AppAuthAdminClient AppAuth(string projectId, string app)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentException.ThrowIfNullOrEmpty(app);
        ThrowIfDisposed();
        return new AppAuthAdminClient(_transport, projectId, app);
    }

    public TenancyClient Tenancy(string projectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ThrowIfDisposed();
        return new TenancyClient(_transport, projectId);
    }

    public FilesClient Files()
    {
        ThrowIfDisposed();
        return new FilesClient(_transport.ForFiles(), null);
    }

    public FilesClient Files(string projectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ThrowIfDisposed();
        return new FilesClient(_transport.ForFiles(), projectId);
    }

    public WebhooksClient Webhooks()
    {
        ThrowIfDisposed();
        return new WebhooksClient(_transport, null);
    }

    public WebhooksClient Webhooks(string projectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ThrowIfDisposed();
        return new WebhooksClient(_transport, projectId);
    }

    public TerraScaleClient WithToken(string? token)
    {
        ThrowIfDisposed();
        return new TerraScaleClient(_lease.Acquire(), _transport.WithSession(_transport.Session.WithToken(token)));
    }

    public TerraScaleClient ForTenant(TenantTokenMinter minter, string tenantId, IReadOnlyList<string>? scopes = null, TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(minter);
        return WithToken(minter.Mint(tenantId, scopes, lifetime));
    }

    public TerraScaleClient WithHeaders(IEnumerable<KeyValuePair<string, string>> headers)
    {
        ThrowIfDisposed();
        return new TerraScaleClient(_lease.Acquire(), _transport.WithSession(_transport.Session.WithHeaders(headers)));
    }

    public TerraScaleClient WithRequestOptions(TerraScaleRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposed();
        return new TerraScaleClient(_lease.Acquire(), _transport.WithPolicy(_transport.Policy.With(options)));
    }

    public void SetToken(string? token)
    {
        ThrowIfDisposed();
        _transport.Session.Token = token;
    }

    public void UpdateToken(string? token) => SetToken(token);

    public void SetBookmark(string? bookmark)
    {
        ThrowIfDisposed();
        _transport.Session.Bookmarks.Set(bookmark);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _lease.Dispose();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static SdkHttpLease CreateLease(TerraScaleClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.HttpClient is { } callerClient)
        {
            return new SdkHttpLease(callerClient, ownsHttpClient: false);
        }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.ConnectTimeout, TimeSpan.Zero);
        var client = options.HttpMessageHandler is { } handler
            ? new HttpClient(handler, options.DisposeHandler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan }
            : new HttpClient(
                new ReadRedirectHandler(new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    PooledConnectionLifetime = PooledConnectionLifetime,
                    ConnectTimeout = options.ConnectTimeout,
                    UseCookies = false,
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                    EnableMultipleHttp2Connections = true,
                }),
                disposeHandler: true)
            {
                Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            };
        return new SdkHttpLease(client, ownsHttpClient: true);
    }

    private static Func<HttpClient, QueueBatcherPool, SdkTransport> CreateTransportFactory(TerraScaleClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var baseAddress = CreateBaseAddress(options);
        var filesBaseAddress = EdgeReadTokenCache.ResolveFilesBaseAddress(baseAddress, options.FilesBaseUrl);
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var header in options.DefaultHeaders ?? new Dictionary<string, string>())
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(header.Key);
            ArgumentNullException.ThrowIfNull(header.Value);
            headers.Add(header);
        }
        if (options.Token is { Length: > 0 } && options.ApiKey is { Length: > 0 } && !string.Equals(options.Token, options.ApiKey, StringComparison.Ordinal))
        {
            throw new ArgumentException("Set either Token or ApiKey, not two different values.", nameof(options));
        }
        var credential = options.Token is { Length: > 0 } ? options.Token : options.ApiKey;
        var session = new SdkSession(credential, new BookmarkTracker(options.Bookmark, options.TimeProvider, options.BookmarkTtl), headers.AsReadOnly(), options.ForwardBookmarks, options.TokenProvider is { } provider ? new SdkTokenSource(provider) : null, new AffinityTracker(null));
        var userJsonOptions = options.TypeInfoResolver is { } resolver ? SdkJson.CreateUserOptions(resolver) : null;
        var timeProvider = options.TimeProvider;
        var policy = SdkPolicy.Create(options.MaxAttempts, options.Timeout, options.NoProgressTimeout);
        var regionHints = new RegionHintCache(baseAddress, options.RegionUrls);
        var autoBatch = options.AutoBatch;
        return (client, queueBatchers) => new SdkTransport(client, baseAddress, session, timeProvider, policy, userJsonOptions, filesBaseAddress, regionHints, queueBatchers, autoBatch);
    }

    private static Uri CreateBaseAddress(TerraScaleClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.BaseUrl);
        if (!options.BaseUrl.IsAbsoluteUri)
        {
            throw new ArgumentException("BaseUrl must be an absolute URI.", nameof(options));
        }
        var text = options.BaseUrl.GetLeftPart(UriPartial.Path);
        return new Uri(text.EndsWith('/') ? text : $"{text}/", UriKind.Absolute);
    }
}
