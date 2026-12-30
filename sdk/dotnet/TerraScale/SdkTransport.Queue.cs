using System.Globalization;
using System.Net;
using System.Text.Json;

namespace TerraScale;

internal sealed partial class SdkTransport
{
    internal string? QueueDbKey(string path) => regionHints is not null ? RegionHintCache.DatabaseRouteKey(path) : null;

    internal async ValueTask<string> ResolveQueueCredentialKeyAsync(CancellationToken cancellationToken)
    {
        var authorized = session.Headers.Count > 0 && HasHeader(session.Headers, "Authorization");
        if (authorized || session.Token is { Length: > 0 } || session.Tokens is null)
        {
            return session.CredentialKey;
        }
        var resolved = await BearerAsync(authorized: false, cancellationToken).ConfigureAwait(false);
        var (bearer, unavailable) = Split(resolved);
        return unavailable is null ? QueueBatcherPool.ComputeCredentialKey(bearer.Token, session.Headers) : session.CredentialKey;
    }

    internal bool HasDynamicQueueToken =>
        session.Tokens is not null && session.Token is null && !(session.Headers.Count > 0 && HasHeader(session.Headers, "Authorization"));

    internal async Task<TOutcome> SendQueueJsonAsync<TOutcome>(
        Uri? cachedUri,
        string path,
        string? dbKey,
        HttpContent content,
        bool idempotent,
        TimeSpan? timeoutOverride,
        Func<ReadOnlyMemory<byte>, HttpResponseMessage, TOutcome> onSuccess,
        CancellationToken cancellationToken)
        where TOutcome : ISdkOutcome<TOutcome>
    {
        using (content)
        {
            var window = timeoutOverride ?? policy.Timeout;
            using var deadline = new SdkDeadline(timeProvider, SdkDuration.Json, window, cancellationToken);
            var authorized = session.Headers.Count > 0 && HasHeader(session.Headers, "Authorization");
            var call = new SdkCall(idempotent, Replayable: true, SdkDuration.Json);
            var attempts = policy.MaxAttempts;
            var reauthorized = false;
            var pinFallback = false;
            string? renewed = null;
            for (var attempt = 1; ; attempt++)
            {
                Uri? pinnedOrigin = !pinFallback && dbKey is not null && regionHints is { HasEntries: true } ? regionHints.TryGet(dbKey, timeProvider) : null;
                var targetUri = pinnedOrigin is null && cachedUri is not null ? cachedUri : new Uri(pinnedOrigin ?? baseAddress, path);
                var resolved = renewed is { } fresh ? (SdkBearerOutcome)new SdkBearer(fresh, Provided: true) : await BearerAsync(authorized, cancellationToken).ConfigureAwait(false);
                var (bearer, unavailable) = Split(resolved);
                if (unavailable is { } bearerFailure)
                {
                    return TOutcome.FromFailure(bearerFailure);
                }
                using var request = new HttpRequestMessage(HttpMethod.Post, targetUri) { Content = content };
                request.Headers.Accept.Add(JsonAccept);
                if (bearer.Token is { Length: > 0 } token)
                {
                    request.Headers.Authorization = session.BearerHeader(token);
                }
                if (session.Headers.Count > 0)
                {
                    ApplyHeaders(request, session.Headers);
                }
                request.Options.Set(ReadRedirectHandler.KeepAddress, true);
                var credentialed = request.Headers.Authorization is not null;
                HttpResponseMessage? response = null;
                try
                {
                    response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                    if (SdkRedirects.FailureOf(request, HttpMethod.Post, targetUri, credentialed, path, response) is { } redirected)
                    {
                        response.Dispose();
                        return TOutcome.FromFailure(redirected);
                    }
                    if (regionHints is not null && dbKey is not null && response.Headers.TryGetValues(EdgeHeaders.Regions, out var regionValues))
                    {
                        foreach (var value in regionValues)
                        {
                            regionHints.Observe(dbKey, value, timeProvider);
                        }
                    }
                    if (pinnedOrigin is not null && dbKey is not null && regionHints is not null && (int)response.StatusCode >= 500)
                    {
                        regionHints.Evict(dbKey, pinnedOrigin);
                        pinFallback = true;
                    }
                    if (response.StatusCode == HttpStatusCode.Unauthorized && bearer.Provided && !reauthorized && session.Tokens is { } tokens)
                    {
                        reauthorized = true;
                        if (await tokens.RenewAsync(bearer.Token, cancellationToken).ConfigureAwait(false) is { } next)
                        {
                            response.Dispose();
                            renewed = next;
                            attempt--;
                            continue;
                        }
                    }
                    var fallback = pinnedOrigin is not null && pinFallback;
                    if (attempt < attempts && RetryDelay(response, call, attempt, fallback) is { } wait && deadline.Allows(wait))
                    {
                        var rejected = await ReadFailureAsync(response, call, deadline, cancellationToken).ConfigureAwait(false);
                        response.Dispose();
                        if (!MayRepeat(call, rejected) || !deadline.Allows(wait))
                        {
                            return TOutcome.FromFailure(rejected);
                        }
                        await Task.Delay(wait, timeProvider, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        using (response)
                        {
                            return TOutcome.FromFailure(await ReadFailureAsync(response, call, deadline, cancellationToken).ConfigureAwait(false));
                        }
                    }
                    using var buffer = await BufferAsync(response, deadline).ConfigureAwait(false);
                    var body = buffer.WrittenMemory;
                    if (body.Span.StartsWith(Utf8Bom))
                    {
                        body = body[Utf8Bom.Length..];
                    }
                    try
                    {
                        return onSuccess(body, response);
                    }
                    catch (JsonException ex)
                    {
                        return TOutcome.FromFailure(new UnexpectedResponse((int)response.StatusCode, ApiErrorCodes.InvalidJson, ex.Message, RequestIdOf(response)));
                    }
                    finally
                    {
                        response.Dispose();
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    response?.Dispose();
                    var timedOut = deadline.TimedOut;
                    EvictPin(dbKey, pinnedOrigin);
                    if (idempotent && attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }
                    return TOutcome.FromFailure(new RequestTimedOut(
                        timedOut
                            ? $"POST {targetUri} {deadline.Describe()}."
                            : string.Create(CultureInfo.InvariantCulture, $"POST {targetUri} exceeded HttpClient.Timeout ({httpClient.Timeout.TotalSeconds:0.###}s)."),
                        OutcomeUnknown: !idempotent));
                }
                catch (OperationCanceledException)
                {
                    response?.Dispose();
                    throw;
                }
                catch (HttpRequestException ex) when (NeverSent(ex) && response is null)
                {
                    EvictPin(dbKey, pinnedOrigin);
                    if (attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }
                    return TOutcome.FromFailure(new TransportFailure($"POST {targetUri} could not connect: {ex.Message}"));
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    response?.Dispose();
                    EvictPin(dbKey, pinnedOrigin);
                    if (idempotent && attempt < attempts && deadline.TryRearm() && await BackoffAsync(attempt, deadline, cancellationToken).ConfigureAwait(false))
                    {
                        continue;
                    }
                    return TOutcome.FromFailure(new TransportFailure($"POST {targetUri} failed: {ex.Message}", OutcomeUnknown: !idempotent));
                }
                finally
                {
                    request.Content = null;
                }
            }
        }
    }
}
