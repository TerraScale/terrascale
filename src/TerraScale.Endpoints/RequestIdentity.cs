using System.Collections;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace TerraScale.Endpoints;

public static class RequestIdentity
{
    public const string Header = "X-Request-ID";
    public const string ProofHeader = "X-TerraScale-Request-Proof";
    public const string OriginalHeaderItemKey = "TerraScale.OriginalRequestId";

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

                return logger.IsEnabled(LogLevel.Debug)
                    ? InvokeScopedAsync(context, next, logger, id)
                    : next(context);
            });
            return app;
        }
    }

    private static async Task InvokeScopedAsync(HttpContext context, RequestDelegate next, ILogger logger, string id)
    {
        using var scope = logger.BeginScope(new RequestIdScope(id));
        await next(context).ConfigureAwait(false);
    }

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
}
