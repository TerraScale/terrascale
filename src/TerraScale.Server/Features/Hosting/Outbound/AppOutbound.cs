using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Outbound;

public delegate ValueTask<ClientCertificateResult> LeaseAppClientCertificate(
    AppKey key,
    string secretName,
    CancellationToken cancellationToken);

public sealed partial class AppOutbound : IAppOutbound, IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly HashSet<string> HopByHopAndForbiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "host",
        "connection",
        "keep-alive",
        "proxy-authenticate",
        "proxy-authorization",
        "proxy-connection",
        "te",
        "trailer",
        "trailers",
        "transfer-encoding",
        "upgrade",
        "content-length",
    };

    internal Abuse.AppAbuseAccounts? Accounts { get; init; }

    private readonly OutboundGuard guard;
    private readonly IAppSecrets secrets;
    private readonly LeaseAppClientCertificate? leaseCertificate;
    private readonly TimeProvider timeProvider;
    private readonly int maxConcurrentPerApp;
    private readonly Lock poolLock = new();
    private readonly Dictionary<AppKey, int> appGates = [];
    private readonly Dictionary<AppKey, HandlerEntry> defaultPools = [];
    private readonly Dictionary<CertPoolKey, HandlerEntry> certPools = [];
    private bool disposed;

    public AppOutbound(
        OutboundGuard guard,
        IAppSecrets secrets,
        LeaseAppClientCertificate? leaseCertificate = null,
        TimeProvider? timeProvider = null,
        int maxConcurrentPerApp = 0)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(secrets);
        this.guard = guard;
        this.secrets = secrets;
        this.leaseCertificate = leaseCertificate;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        var limit = maxConcurrentPerApp > 0 ? maxConcurrentPerApp : guard.Policy.MaxConcurrentPerApp;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        this.maxConcurrentPerApp = limit;
        var interval = TimeSpan.FromMinutes(1);
        sweep = this.timeProvider.CreateTimer(static state => ((AppOutbound)state!).TrimIdle(), this, interval, interval);
    }

    public async ValueTask<AppOutboundResult> SendAsync(AppOutboundRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        return guard.ValidateUrl(request.Url, request.Allow) switch
        {
            HostFailure failure => failure,
            OutboundAllowed allowed => await SendAllowedAsync(request, allowed.Uri, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AppOutboundResult> SendAllowedAsync(
        AppOutboundRequest request,
        Uri uri,
        CancellationToken cancellationToken)
    {
        if (!IsValidHttpMethod(request.Method))
        {
            return HostFailure.Invalid("The HTTP method is invalid.");
        }

        var headerTimeout = request.HeaderTimeout > TimeSpan.Zero ? request.HeaderTimeout : TimeSpan.FromSeconds(30);
        if (!TryEnter(request.Key))
        {
            return new HostFailure("limit_exceeded", "Concurrent outbound request limit reached. Retry in 1 second.", Retryable: true);
        }

        IDisposable? quotaLease = null;
        HandlerEntry? poolEntry = null;
        var released = 0;

        void Release()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                quotaLease?.Dispose();
                poolEntry?.Release();
                Leave(request.Key);
            }
        }

        try
        {
            if (Accounts is not null)
            {
                var admission = await Accounts.CheckOutboundAsync(request.Key.ProjectId, cancellationToken).ConfigureAwait(false);
                quotaLease = admission.Lease;
                if (admission.Refusal is { } refusal)
                {
                    Release();
                    return new HostFailure("limit_exceeded", refusal.Message, Retryable: true);
                }
            }

            var resolvedHeaders = await ResolveHeadersAsync(request, cancellationToken).ConfigureAwait(false);
            var headers = resolvedHeaders switch
            {
                ResolvedHeaders ok => ok.Headers,
                HostFailure => null,
            };
            if (resolvedHeaders is HostFailure headerFailure)
            {
                Release();
                return headerFailure;
            }

            if (string.IsNullOrWhiteSpace(request.ClientCertificate))
            {
                poolEntry = AcquireDefaultEntry(request.Key);
            }
            else
            {
                if (leaseCertificate is null)
                {
                    Release();
                    return HostFailure.Unavailable("Client certificates are not configured.");
                }

                var certOutcome = await leaseCertificate(request.Key, request.ClientCertificate, cancellationToken).ConfigureAwait(false);
                switch (certOutcome)
                {
                    case ClientCertificateLease lease:
                        poolEntry = AcquireCertEntry(request.Key, request.ClientCertificate, lease);
                        break;
                    case HostFailure failure:
                        RetireCertEntries(request.Key, request.ClientCertificate);
                        Release();
                        return failure;
                }
            }

            if (poolEntry is null)
            {
                Release();
                return HostFailure.Unavailable("No outbound client is available.");
            }

            var message = BuildMessage(new HttpMethod(request.Method.ToUpperInvariant()), uri, headers!, request.Body);
            HttpResponseMessage response;
            using (var timeoutCts = new CancellationTokenSource(headerTimeout, timeProvider))
            using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken))
            {
                try
                {
                    response = await poolEntry.Client
                        .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    message.Dispose();
                    throw;
                }
            }

            response.Content = new TrackedHttpContent(response.Content, Release);
            return response;
        }
        catch (HttpRequestException ex) when (FindFailure(ex) is { } failure)
        {
            Release();
            return failure;
        }
        catch (IOException ex) when (FindFailure(ex) is { } failure)
        {
            Release();
            return failure;
        }
        catch (OutboundFailureException ex)
        {
            Release();
            return ex.Failure;
        }
        catch (OperationCanceledException)
        {
            Release();
            return HostFailure.Timeout();
        }
        catch (HttpRequestException)
        {
            Release();
            return HostFailure.Upstream("The upstream request failed.");
        }
        catch (IOException)
        {
            Release();
            return HostFailure.Upstream("The upstream connection failed.");
        }
        catch (Exception)
        {
            Release();
            return HostFailure.Internal();
        }
    }

    public void Dispose()
    {
        List<HandlerEntry> toDispose = [];
        lock (poolLock)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            sweep.Dispose();
            foreach (var entry in defaultPools.Values)
            {
                if (entry.MarkRetired())
                {
                    toDispose.Add(entry);
                }
            }

            defaultPools.Clear();

            foreach (var entry in certPools.Values)
            {
                if (entry.MarkRetired())
                {
                    toDispose.Add(entry);
                }
            }

            certPools.Clear();
        }

        for (var i = 0; i < toDispose.Count; i++)
        {
            toDispose[i].DisposeUnderlying();
        }
    }

    private HandlerEntry? AcquireDefaultEntry(AppKey key)
    {
        lock (poolLock)
        {
            if (disposed)
            {
                return null;
            }

            if (!defaultPools.TryGetValue(key, out var entry) || entry.Retired)
            {
                if (!MakeRoom())
                {
                    return null;
                }
                entry = new HandlerEntry(this, CreateClient(certificate: null), lease: null);
                defaultPools[key] = entry;
            }

            entry.Acquire();
            return entry;
        }
    }

    private HandlerEntry? AcquireCertEntry(AppKey key, string secretName, ClientCertificateLease lease)
    {
        if (key.Preview is not null)
        {
            secretName += "/" + lease.Certificate.Thumbprint;
        }
        var poolKey = new CertPoolKey(key, secretName, lease.SecretVersion);
        HandlerEntry? selected = null;
        var keepLease = false;
        List<HandlerEntry> toDispose = [];

        lock (poolLock)
        {
            if (disposed)
            {
                lease.Dispose();
                return null;
            }

            if (certPools.TryGetValue(poolKey, out var existing) && !existing.Retired)
            {
                existing.Acquire();
                selected = existing;
            }
            else
            {
                List<CertPoolKey> staleKeys = [];
                var hasNewer = false;
                foreach (var (k, _) in certPools)
                {
                    if (k.App == key && string.Equals(k.SecretName, secretName, StringComparison.Ordinal))
                    {
                        if (k.Version > lease.SecretVersion)
                        {
                            hasNewer = true;
                        }
                        else if (k.Version < lease.SecretVersion)
                        {
                            staleKeys.Add(k);
                        }
                    }
                }

                if (!MakeRoom())
                {
                    lease.Dispose();
                    return null;
                }
                var created = new HandlerEntry(this, CreateClient(lease.Certificate), lease);
                created.Acquire();
                keepLease = true;

                if (hasNewer)
                {
                    created.MarkRetired();
                }
                else
                {
                    for (var i = 0; i < staleKeys.Count; i++)
                    {
                        if (certPools.Remove(staleKeys[i], out var stale) && stale.MarkRetired())
                        {
                            toDispose.Add(stale);
                        }
                    }

                    certPools[poolKey] = created;
                }

                selected = created;
            }
        }

        if (!keepLease)
        {
            lease.Dispose();
        }

        for (var i = 0; i < toDispose.Count; i++)
        {
            toDispose[i].DisposeUnderlying();
        }

        return selected;
    }

    private void RetireCertEntries(AppKey key, string secretName)
    {
        List<HandlerEntry> toDispose = [];
        lock (poolLock)
        {
            List<CertPoolKey> matches = [];
            foreach (var k in certPools.Keys)
            {
                if (k.App == key && string.Equals(k.SecretName, secretName, StringComparison.Ordinal))
                {
                    matches.Add(k);
                }
            }

            for (var i = 0; i < matches.Count; i++)
            {
                if (certPools.Remove(matches[i], out var entry) && entry.MarkRetired())
                {
                    toDispose.Add(entry);
                }
            }
        }

        for (var i = 0; i < toDispose.Count; i++)
        {
            toDispose[i].DisposeUnderlying();
        }
    }

    private void ReleaseEntry(HandlerEntry entry)
    {
        bool shouldDispose;
        lock (poolLock)
        {
            shouldDispose = entry.ReleaseLocked();
        }

        if (shouldDispose)
        {
            entry.DisposeUnderlying();
        }
    }

    private HttpClient CreateClient(System.Security.Cryptography.X509Certificates.X509Certificate2? certificate)
    {
        var policy = guard.Policy;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = policy.PooledConnectionLifetime ?? TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = policy.PooledConnectionIdleTimeout ?? TimeSpan.FromSeconds(30),
            ConnectTimeout = policy.ConnectTimeout ?? TimeSpan.FromSeconds(10),
            MaxConnectionsPerServer = policy.MaxConnectionsPerServer,
            MaxResponseDrainSize = 0,
            ResponseDrainTimeout = TimeSpan.Zero,
            MaxResponseHeadersLength = policy.MaxResponseHeadersLengthKb,
            ConnectCallback = guard.ConnectAsync,
        };

        if (certificate is not null)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = [certificate],
            };
        }

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    private async ValueTask<ResolvedHeadersResult> ResolveHeadersAsync(AppOutboundRequest request, CancellationToken cancellationToken)
    {
        var remaining = HttpFetchModule.MaxTotalHeaderBytes;
        var connectionNominated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < request.Headers.Count; i++)
        {
            var (name, value) = request.Headers[i];
            remaining -= Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(value);
            if (remaining < 0)
            {
                return HostFailure.Limit("Combined headers exceed the byte limit.");
            }

            if (name.Equals("connection", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(value))
            {
                var tokens = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (var j = 0; j < tokens.Length; j++)
                {
                    connectionNominated.Add(tokens[j]);
                }
            }
        }

        var secretNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var secretValues = new List<KeyValuePair<string, string>>(request.SecretHeaders.Count);
        Dictionary<string, string>? secretCache = null;

        for (var i = 0; i < request.SecretHeaders.Count; i++)
        {
            var (rawName, template) = request.SecretHeaders[i];
            var name = rawName.Trim();
            if (!IsValidHeaderName(name) || IsStrippedHeader(name, connectionNominated))
            {
                return HostFailure.Invalid("A secret header name is not allowed.");
            }

            if (HasForbiddenValueChars(template))
            {
                return HostFailure.Invalid("A header value contains invalid control characters.");
            }

            remaining -= Encoding.UTF8.GetByteCount(name);
            secretCache ??= new Dictionary<string, string>(StringComparer.Ordinal);
            var expanded = await ExpandTemplateAsync(request.Key, template, secretCache, Math.Min(remaining, HttpFetchModule.MaxHeaderValueBytes), cancellationToken).ConfigureAwait(false);
            switch (expanded)
            {
                case ExpandedValue ok:
                    if (HasForbiddenValueChars(ok.Value))
                    {
                        return HostFailure.Invalid("A header value contains invalid control characters.");
                    }

                    remaining -= Encoding.UTF8.GetByteCount(ok.Value);
                    secretNames.Add(name);
                    secretValues.Add(new KeyValuePair<string, string>(name, ok.Value));
                    break;
                case HostFailure failure:
                    return failure;
            }
        }

        var output = new List<KeyValuePair<string, string>>(request.Headers.Count + secretValues.Count);
        for (var i = 0; i < request.Headers.Count; i++)
        {
            var (rawName, value) = request.Headers[i];
            var name = rawName.Trim();
            if (!IsValidHeaderName(name))
            {
                return HostFailure.Invalid("A header name is invalid.");
            }

            if (HasForbiddenValueChars(value))
            {
                return HostFailure.Invalid("A header value contains invalid control characters.");
            }

            if (IsStrippedHeader(name, connectionNominated) || secretNames.Contains(name))
            {
                continue;
            }

            output.Add(new KeyValuePair<string, string>(name, value));
        }

        output.AddRange(secretValues);
        return new ResolvedHeaders(output);
    }

    private async ValueTask<ExpandedResult> ExpandTemplateAsync(
        AppKey key,
        string template,
        Dictionary<string, string> cache,
        int remaining,
        CancellationToken cancellationToken)
    {
        const string limitMessage = "Expanded headers exceed the byte limit.";
        if (remaining < 0 || Encoding.UTF8.GetByteCount(template) > HttpFetchModule.MaxHeaderValueBytes)
        {
            return HostFailure.Limit(limitMessage);
        }

        if (!template.Contains("{{", StringComparison.Ordinal))
        {
            if (Encoding.UTF8.GetByteCount(template) > remaining)
            {
                return HostFailure.Limit(limitMessage);
            }

            return new ExpandedValue(template);
        }

        var builder = new StringBuilder(template.Length);
        var pos = 0;
        while (pos < template.Length)
        {
            var start = template.IndexOf("{{", pos, StringComparison.Ordinal);
            remaining -= Encoding.UTF8.GetByteCount(template.AsSpan(pos, (start < 0 ? template.Length : start) - pos));
            if (remaining < 0)
            {
                return HostFailure.Limit(limitMessage);
            }

            if (start < 0)
            {
                builder.Append(template, pos, template.Length - pos);
                break;
            }

            builder.Append(template, pos, start - pos);
            var end = template.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (end < 0)
            {
                return HostFailure.Invalid("A secret header template is malformed.");
            }

            var secretName = template[(start + 2)..end];
            if (!IsValidSecretName(secretName))
            {
                return HostFailure.Invalid("A secret header template references an invalid secret name.");
            }

            if (!cache.TryGetValue(secretName, out var secretValue))
            {
                var opened = await secrets.OpenAsync(key, secretName, cancellationToken).ConfigureAwait(false);
                switch (opened)
                {
                    case HostFailure failure:
                        return failure;
                    case AppSecret secret:
                        try
                        {
                            if (secret.Kind != AppSecretKind.Text)
                            {
                                return HostFailure.Forbidden("Only text secrets can be used in headers.");
                            }

                            if (secret.Value.Length > remaining)
                            {
                                return HostFailure.Limit(limitMessage);
                            }

                            try
                            {
                                secretValue = StrictUtf8.GetString(secret.Value);
                            }
                            catch (DecoderFallbackException)
                            {
                                return HostFailure.Invalid("The secret value is not valid UTF-8 text.");
                            }

                            cache[secretName] = secretValue;
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(secret.Value);
                        }
                        break;
                }
            }

            remaining -= Encoding.UTF8.GetByteCount(secretValue.AsSpan());
            if (remaining < 0)
            {
                return HostFailure.Limit(limitMessage);
            }

            builder.Append(secretValue);
            pos = end + 2;
        }

        return new ExpandedValue(builder.ToString());
    }

    private static HttpRequestMessage BuildMessage(
        HttpMethod method,
        Uri uri,
        List<KeyValuePair<string, string>> headers,
        ReadOnlyMemory<byte> body)
    {
        var message = new HttpRequestMessage(method, uri);
        if (!body.IsEmpty)
        {
            message.Content = new ReadOnlyMemoryContent(body);
        }

        for (var i = 0; i < headers.Count; i++)
        {
            var (name, value) = headers[i];
            if (!message.Headers.TryAddWithoutValidation(name, value) && message.Content is { } content)
            {
                _ = content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return message;
    }

    private static bool IsStrippedHeader(string name, HashSet<string> connectionNominated) =>
        HopByHopAndForbiddenHeaders.Contains(name)
        || connectionNominated.Contains(name)
        || name.StartsWith("x-ts-", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidHttpMethod(string? method) =>
        method is { Length: > 0 and <= 16 } && method.All(static c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z');

    private static bool IsValidHeaderName(string name)
    {
        if (name.Length is 0 or > 128)
        {
            return false;
        }

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c is <= ' ' or >= '\x7F' or '(' or ')' or '<' or '>' or '@' or ',' or ';' or ':' or '\\' or '"' or '/' or '[' or ']' or '?' or '=' or '{' or '}')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidSecretName(string name)
    {
        if (name.Length is 0 or > 64)
        {
            return false;
        }

        var first = name[0];
        if (first is not ((>= 'A' and <= 'Z') or '_'))
        {
            return false;
        }

        for (var i = 1; i < name.Length; i++)
        {
            var c = name[i];
            if (c is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasForbiddenValueChars(string value) =>
        value.AsSpan().ContainsAny('\r', '\n', '\0');

    private static HostFailure? FindFailure(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is OutboundFailureException failed)
            {
                return failed.Failure;
            }
        }

        return null;
    }

    private readonly record struct CertPoolKey(AppKey App, string SecretName, long Version);

    private sealed record ResolvedHeaders(List<KeyValuePair<string, string>> Headers);
    private readonly union ResolvedHeadersResult(ResolvedHeaders, HostFailure);

    private sealed record ExpandedValue(string Value);
    private readonly union ExpandedResult(ExpandedValue, HostFailure);

    private sealed class HandlerEntry(AppOutbound owner, HttpClient client, ClientCertificateLease? lease)
    {
        private int inFlight;
        private bool retired;
        private bool underlyingDisposed;

        public HttpClient Client { get; } = client;
        public bool Retired => retired;
        public bool Idle => inFlight == 0;
        public long LastUse { get; private set; }

        public void Acquire() => inFlight++;

        public bool MarkRetired()
        {
            retired = true;
            if (inFlight == 0 && !underlyingDisposed)
            {
                underlyingDisposed = true;
                return true;
            }

            return false;
        }

        public bool ReleaseLocked()
        {
            if (inFlight > 0)
            {
                inFlight--;
                LastUse = owner.timeProvider.GetTimestamp();
            }

            if (retired && inFlight == 0 && !underlyingDisposed)
            {
                underlyingDisposed = true;
                return true;
            }

            return false;
        }

        public void Release() => owner.ReleaseEntry(this);

        public void DisposeUnderlying()
        {
            Client.Dispose();
            lease?.Dispose();
        }
    }
}
