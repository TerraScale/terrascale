using System.Collections;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace TerraScale.Endpoints;

public static class RequestIdentity
{
    public const string Header = "X-Request-ID";
    public const string ProofHeader = "X-TerraScale-Request-Proof";
    public const string OriginalHeaderItemKey = "TerraScale.OriginalRequestId";
    private static readonly AsyncLocal<string?> Current = new();
    private static bool hasPropagation;

    public static bool IsValid(string? value) => value is { Length: 26 } && value[0] is >= '0' and <= '7'
        && value.All(character => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(character, StringComparison.Ordinal));

    public static string Sign(string id, string secret) => Convert.ToHexString(HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes("terrascale.request-id.v1\n" + id)));

    extension(WebApplication app)
    {
        public WebApplication UseTerraScaleRequestIdentity(Func<string> newId, string? secret)
        {
            ArgumentNullException.ThrowIfNull(app);
            ArgumentNullException.ThrowIfNull(newId);
            secret = ProofKey(secret);
            var logger = app.Logger;
            app.Use((context, next) =>
            {
                var requestHeaders = context.Request.Headers;
                string id;
                if (secret is { Length: > 0 }
                    && requestHeaders.TryGetValue(ProofHeader, out var proofs)
                    && proofs.Count == 1
                    && proofs[0] is { Length: 64 } proof
                    && requestHeaders.TryGetValue(Header, out var ids)
                    && ids.Count == 1
                    && ids[0] is { } candidate
                    && IsValid(candidate)
                    && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(candidate, secret)), Encoding.ASCII.GetBytes(proof)))
                {
                    id = candidate;
                }
                else
                {
                    id = newId();
                }

                requestHeaders.Remove(ProofHeader);
                if (requestHeaders.TryGetValue(Header, out var incomingHeader))
                {
                    context.Items[OriginalHeaderItemKey] = incomingHeader.ToString();
                    requestHeaders[Header] = id;
                }

                context.TraceIdentifier = id;
                context.Response.Headers[Header] = id;

                var trackCurrent = secret is { Length: > 0 } || Volatile.Read(ref hasPropagation);
                var logScope = logger.IsEnabled(LogLevel.Debug);
                if (!trackCurrent && !logScope)
                {
                    return next(context);
                }

                return InvokeScopedAsync(context, next, logger, id, trackCurrent, logScope);
            });
            return app;
        }
    }

    private static async Task InvokeScopedAsync(
        HttpContext context,
        RequestDelegate next,
        ILogger logger,
        string id,
        bool trackCurrent,
        bool logScope)
    {
        var previous = trackCurrent ? Current.Value : null;
        if (trackCurrent)
        {
            Current.Value = id;
        }

        using var scope = logScope ? logger.BeginScope(new RequestIdScope(id)) : null;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            if (trackCurrent)
            {
                Current.Value = previous;
            }
        }
    }

    public static HttpMessageHandler Wrap(HttpMessageHandler inner, string? secret) => new Propagation(ProofKey(secret)) { InnerHandler = inner };

    public static DelegatingHandler CreatePropagationHandler(string? secret, Uri origin) => new Propagation(ProofKey(secret), origin);

    private static string? ProofKey(string? previous) =>
        Environment.GetEnvironmentVariable("TERRASCALE_REQUEST_PROOF_KEY_FILE") is { Length: > 0 } path
            ? File.ReadAllText(path).TrimEnd('\r', '\n')
            : Environment.GetEnvironmentVariable("TERRASCALE_REQUEST_PROOF_KEY") is { Length: > 0 } key ? key : previous;

    private readonly struct RequestIdScope(string id) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => 1;

        public KeyValuePair<string, object?> this[int index] => index == 0
            ? new KeyValuePair<string, object?>("request_id", id)
            : throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            yield return new KeyValuePair<string, object?>("request_id", id);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => $"request_id:{id}";
    }

    private sealed class Propagation : DelegatingHandler
    {
        private readonly string? secret;
        private readonly Uri? origin;

        public Propagation(string? secret, Uri? origin = null)
        {
            this.secret = secret;
            this.origin = origin;
            Volatile.Write(ref hasPropagation, true);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Remove(Header);
            request.Headers.Remove(ProofHeader);
            if (Current.Value is { } id && secret is { Length: > 0 }
                && (origin is null || origin.Scheme == Uri.UriSchemeHttps && request.RequestUri is { } destination
                    && Uri.Compare(origin, destination, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0))
            {
                request.Headers.Add(Header, id);
                request.Headers.Add(ProofHeader, Sign(id, secret));
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
