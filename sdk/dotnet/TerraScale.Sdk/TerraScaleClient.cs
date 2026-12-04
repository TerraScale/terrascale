namespace TerraScale.Sdk;

public sealed class TerraScaleClientOptions
{
    public required Uri BaseUrl { get; init; }

    public string? Token { get; init; }

    public HttpClient? HttpClient { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(100);
}

public sealed class TerraScaleClient : IDisposable
{
    private readonly SdkHttpLease _lease;
    private readonly SdkTransport _transport;
    private int _disposed;

    public TerraScaleClient(TerraScaleClientOptions options)
        : this(CreateBaseAddress(options), CreateLease(options), options.Token)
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

    private TerraScaleClient(Uri baseAddress, SdkHttpLease lease, string? token)
        : this(lease, new SdkTransport(lease.HttpClient, baseAddress, token), baseAddress)
    {
    }

    private TerraScaleClient(SdkHttpLease lease, SdkTransport transport, Uri baseAddress)
    {
        _lease = lease;
        _transport = transport;
        BaseUrl = baseAddress;
        Discovery = new DiscoveryClient(transport);
        Auth = new AuthClient(transport);
        Projects = new ProjectsClient(transport);
        Billing = new BillingClient(transport);
    }

    public Uri BaseUrl { get; }

    public string? Token => _transport.Token;

    public DiscoveryClient Discovery { get; }

    public AuthClient Auth { get; }

    public ProjectsClient Projects { get; }

    public BillingClient Billing { get; }

    public DatabaseClient Database(string projectId, string database)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentException.ThrowIfNullOrEmpty(database);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new DatabaseClient(_transport, projectId, database);
    }

    public FilesClient Files(string projectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new FilesClient(_transport, projectId);
    }

    public TerraScaleClient WithToken(string? token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new TerraScaleClient(_lease.Acquire(), _transport.WithToken(token), BaseUrl);
    }

    public void SetToken(string? token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _transport.Token = token;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _lease.Dispose();
        }
    }

    private static SdkHttpLease CreateLease(TerraScaleClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.HttpClient is { } callerClient)
        {
            return new SdkHttpLease(callerClient, ownsHttpClient: false);
        }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Timeout, TimeSpan.Zero);
        return new SdkHttpLease(new HttpClient { Timeout = options.Timeout }, ownsHttpClient: true);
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
