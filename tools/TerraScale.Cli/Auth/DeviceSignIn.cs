using System.Net;
using System.Text.Json;

namespace TerraScale.Cli.Auth;

internal static partial class CliConnections
{
    private sealed record Challenge(string DeviceCode, string UserCode, string VerificationUriComplete, int ExpiresIn, int Interval);
    private sealed record Approval(string AccessToken, int ExpiresIn);
    private sealed record Problem(string Code);

    private static async Task<SessionResult> LoadAsync(SessionStore store, Uri endpoint, CancellationToken ct)
    {
        var session = await store.ReadAsync(ct);
        if (session == null || session.Endpoint != endpoint.AbsoluteUri || string.IsNullOrWhiteSpace(session.AccessToken))
        {
            return Missing;
        }
        if (session.ExpiresAt > Clock.GetUtcNow())
        {
            using var request = Authorized(endpoint, "auth/me", session.AccessToken, HttpMethod.Get);
            using var response = await Client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                return session;
            }
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                return Unavailable;
            }
        }
        await store.DeleteAsync();
        return Missing;
    }

    private static async Task<SessionResult> SignInAsync(Uri endpoint, bool json, CancellationToken ct)
    {
        var machine = Environment.MachineName;
        var deviceName = machine[..Math.Min(machine.Length, 64)];
        using var response = await Client.PostAsJsonAsync(new Uri(endpoint, "auth/device/code"),
            new { client = "cli", deviceName }, Program.CompactJson, ct);
        if (!response.IsSuccessStatusCode)
        {
            return new CliAuthFailure("Could not start sign-in. Check the endpoint and try again.", "sign_in_failed");
        }
        var challenge = await response.Content.ReadFromJsonAsync<Challenge>(Program.CompactJson, ct);
        if (challenge is not { ExpiresIn: > 0 and <= 86400, Interval: > 0 and <= 86400, DeviceCode.Length: > 0, UserCode.Length: > 0 }
            || string.IsNullOrEmpty(challenge.VerificationUriComplete) || Program.HasControlChars(challenge.VerificationUriComplete)
            || !Uri.TryCreate(challenge.VerificationUriComplete, UriKind.Absolute, out var link)
            || link.UserInfo.Length != 0 || !(link.Scheme == "https" || link.Scheme == "http" && link.IsLoopback))
        {
            return new CliAuthFailure("Check the sign-in endpoint and try again.", "invalid_challenge");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(challenge.ExpiresIn));
        var token = deadline.Token;
        var url = link.AbsoluteUri;
        if (json)
        {
            WriteJson(new { server = endpoint.Authority, verificationUriComplete = url, challenge.UserCode, challenge.ExpiresIn });
        }
        else
        {
            if (endpoint.Host != "terrascale.tech" && !endpoint.Host.EndsWith(".terrascale.tech", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"Sign in to {endpoint.Authority}");
            }
            var hyperlink = !Console.IsErrorRedirected && (Environment.GetEnvironmentVariable("TERM_PROGRAM") is "iTerm.app" or "WezTerm" or "vscode" or "ghostty"
                || Environment.GetEnvironmentVariable("WT_SESSION") != null || Environment.GetEnvironmentVariable("VTE_VERSION") != null
                || Environment.GetEnvironmentVariable("TERM") == "xterm-kitty");
            Console.Error.WriteLine(hyperlink ? $"\e]8;;{url}\e\\{url}\e]8;;\e\\" : url);
            Console.Error.WriteLine($"Check that the page shows {Clean(challenge.UserCode)}.");
        }
        var interval = challenge.Interval;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), Clock, token);
                try
                {
                    using var poll = await Client.PostAsJsonAsync(new Uri(endpoint, "auth/device/token"),
                        new { challenge.DeviceCode }, Program.CompactJson, token);
                    if (poll.IsSuccessStatusCode)
                    {
                        var approval = await poll.Content.ReadFromJsonAsync<Approval>(Program.CompactJson, token);
                        if (approval is { AccessToken.Length: > 0, ExpiresIn: > 0 })
                        {
                            return new Session(endpoint.AbsoluteUri, approval.AccessToken, Clock.GetUtcNow().AddSeconds(approval.ExpiresIn));
                        }
                        return Unavailable;
                    }
                    if ((int)poll.StatusCode >= 500 || poll.StatusCode == HttpStatusCode.RequestTimeout)
                    {
                        continue;
                    }
                    var code = poll.StatusCode == HttpStatusCode.TooManyRequests ? "slow_down"
                        : (await poll.Content.ReadFromJsonAsync<Problem>(Program.CompactJson, token))?.Code;
                    switch (code)
                    {
                        case "authorization_pending": continue;
                        case "slow_down": interval += 5; continue;
                        case "access_denied": return new CliAuthFailure("Sign-in denied. Run ts login to try again.", code);
                        case "expired_token": return Expired;
                        default: return new CliAuthFailure("Sign-in failed. Run ts login again.", "sign_in_failed");
                    }
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !token.IsCancellationRequested)
                {
                    continue;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Expired;
        }
    }

    private static readonly CliAuthFailure Expired = new("The link expired. Run ts login again.", "expired_token");

    internal static void WriteJson(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Program.CompactJson));

    internal static async ValueTask<int> LogoutAsync(string? url, bool json, CancellationToken ct)
    {
        try
        {
            var endpoint = Endpoint(url ?? (await ReadLinkAsync(LinkPath(null), ct))?.Endpoint ?? DefaultEndpoint);
            if (endpoint == null)
            {
                return Program.Error(InvalidEndpoint.Message, json, InvalidEndpoint.Code);
            }
            var store = new SessionStore(endpoint);
            if (url == null && !store.Trusted)
            {
                var error = Untrusted(endpoint);
                return Program.Error(error.Message, json, error.Code);
            }
            await using var lease = await store.LockAsync(ct);
            if (await store.ReadAsync(ct) is { } session && session.Endpoint == endpoint.AbsoluteUri)
            {
                try
                {
                    using var request = Authorized(endpoint, "auth/logout", session.AccessToken, HttpMethod.Post);
                    using var response = await Client.SendAsync(request, ct);
                    if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Unauthorized)
                    {
                        return LogoutFailure(json);
                    }
                }
                finally
                {
                    await store.DeleteAsync();
                }
            }
            if (json)
            {
                WriteJson(new { signedOut = true });
            }
            else
            {
                Console.WriteLine("Signed out.");
            }
            return 0;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return LogoutFailure(json);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return Program.Error("Check your TerraScale config folder and run ts logout again.", json, "configuration");
        }
    }

    private static int LogoutFailure(bool json) =>
        Program.Error("Removed local sign-in. End the session in your TerraScale account settings.", json, "revocation_failed");
}
