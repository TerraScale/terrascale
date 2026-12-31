using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth.Device;

public readonly record struct PendingDevice;
public readonly record struct SlowPoll;
public readonly record struct DeniedDevice;
public readonly record struct ExpiredDevice;
public readonly record struct DeviceUnavailable;
public readonly record struct RestartDeviceLogin;
public readonly union DevicePoll(RestartDeviceLogin, DeviceSession, PendingDevice, SlowPoll, DeniedDevice, ExpiredDevice, DeviceUnavailable);

public sealed record DeviceCall(string Route, string Key, string Action, string? UserId = null);
public sealed record DeviceReply(string Status, string? Name = null, string? Country = null, string? Token = null, string? Email = null);
public sealed record DeviceCodes(string DeviceCode, string UserCode, string VerificationUri, string VerificationUriComplete, int ExpiresIn, int Interval);
public readonly record struct DeviceCapacity;
public readonly union DeviceCreation(DeviceCodes, DeviceCapacity);

public sealed class DeviceService(
    ReplicationConfig config, PeerDiscovery discovery, CryptoService crypto, TimeProvider time,
    AuthLedger ledger, AuthStore users, SystemStore sessions) : BackgroundService
{
    public const string Path = "/internal/auth/device";
    private const string Alphabet = "ACDEFGHJKMNPQRTUVWXY34679";
    private const int Interval = 3;
    private const int Lifetime = 600;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Grant> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Grant> _codes = new(StringComparer.Ordinal);
    private readonly HttpClient _http = InternalPeerHttpFactory.CreateClient(connectTimeout: TimeSpan.FromSeconds(2));
    private readonly string _route = RouteFor(config.NodeId);

    private sealed class Grant(string hash, string code, SignInClient client, DateTimeOffset now)
    {
        public string Hash { get; } = hash;
        public string Code { get; } = code;
        public SignInClient Client { get; } = client;
        public DateTimeOffset Expires { get; } = now.AddSeconds(Lifetime);
        public DateTimeOffset Next { get; set; } = now.AddSeconds(Interval);
        public string? UserId { get; set; }
        public bool Denied { get; set; }
        public bool Exchanging { get; set; }
        public bool Failed { get; set; }
    }

    private static string RouteFor(string node)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(node));
        return new string(bytes.Take(6).Select(static b => Alphabet[b % Alphabet.Length]).ToArray());
    }

    public static bool ValidCode(string code) => code is { Length: 16 } && code.All(Alphabet.Contains);

    public DeviceCreation Create(string name, string? country, string uri)
    {
        var secret = _route + CryptoService.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        lock (_gate)
        {
            if (_devices.Count >= 50000) { return new DeviceCapacity(); }
            string code;
            do { code = _route + RandomNumberGenerator.GetString(Alphabet, 10); } while (_codes.ContainsKey(code));
            var grant = new Grant(crypto.HashToken(secret), code, new SignInClient(SignInClient.Cli, name, country), time.GetUtcNow());
            _devices.Add(grant.Hash, grant);
            _codes.Add(code, grant);
            return new DeviceCodes(secret, code, uri, $"{uri}?code={code}", Lifetime, Interval);
        }
    }

    public async ValueTask<DevicePoll> PollAsync(string secret, CancellationToken ct)
    {
        var reply = await SendAsync(new DeviceCall(secret[..6], crypto.HashToken(secret), "poll"), ct);
        if (reply is { Status: "issued", Token: { } token, Email: { } email })
        {
            return new DeviceSession(token, (int)SystemStore.SessionLifetime.TotalSeconds, email);
        }
        if (reply.Status == "authorization_pending") { return new PendingDevice(); }
        if (reply.Status == "slow_down") { return new SlowPoll(); }
        if (reply.Status == "access_denied") { return new DeniedDevice(); }
        if (reply.Status == "expired_token") { return new ExpiredDevice(); }
        if (reply.Status == "sign_in_failed") { return new RestartDeviceLogin(); }
        return new DeviceUnavailable();
    }

    public async ValueTask<DeviceReply> SendAsync(DeviceCall call, CancellationToken ct)
    {
        if (call.Route == _route) { return await ServeAsync(call, ct); }
        var peer = discovery.GetPeers().FirstOrDefault(p => RouteFor(p.Node) == call.Route);
        if (peer is null) { return new("expired_token"); }
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{peer.Url}{Path}", UriKind.Absolute));
            request.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, config.PeerSecretValue);
            request.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, config.NodeId);
            request.Content = JsonContent.Create(call, options: ServerJson.Options);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            using var response = await _http.SendAsync(request, linked.Token);
            if (!response.IsSuccessStatusCode) { return new("unavailable"); }
            return await response.Content.ReadFromJsonAsync<DeviceReply>(ServerJson.Options, ct) ?? new DeviceReply("unavailable");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new("unavailable");
        }
    }

    internal async ValueTask<DeviceReply> ServeAsync(DeviceCall call, CancellationToken ct)
    {
        Grant grant;
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var index = call.Action == "poll" ? _devices : _codes;
            if (call.Route != _route || !index.TryGetValue(call.Key, out var found) || found.Expires <= now)
            {
                return new("expired_token");
            }
            grant = found;
            if (call.Action == "view") { return new("view", grant.Client.System, grant.Client.Country); }
            if (call.Action is "approve" or "deny" && call.UserId is { Length: > 0 })
            {
                _codes.Remove(grant.Code);
                grant.Denied = call.Action == "deny";
                grant.UserId = call.UserId;
                return new(call.Action);
            }
            if (call.Action != "poll") { return new("expired_token"); }
            if (grant.Failed) { return new("sign_in_failed"); }
            if (grant.Exchanging || now < grant.Next) { return new("slow_down"); }
            grant.Next = now.AddSeconds(Interval);
            if (grant.UserId is null) { return new("authorization_pending"); }
            if (grant.Denied)
            {
                _devices.Remove(grant.Hash);
                return new("access_denied");
            }
            grant.Exchanging = true;
        }

        DeviceReply? result = null;
        var redeemed = false;
        try
        {
            var lookup = await users.GetUserByIdAsync(grant.UserId, ct);
            switch (lookup)
            {
                case SystemStorageError:
                    return result = new("unavailable");
                case UserNotFound or UserInfo { EmailVerified: false }:
                    return result = new("access_denied");
                case UserInfo:
                    break;
            }

            if (time.GetUtcNow() >= grant.Expires) { return result = new("expired_token"); }
            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(13));
            var redemption = new Redemption(RedemptionKind.DeviceCode, grant.Hash, grant.UserId, id, null, grant.Expires);
            switch (await ledger.RecordAndCheckAsync([redemption], ct))
            {
                case SystemStorageError:
                    return result = await CheckRedemptionAsync(grant.Hash, ct);
                case ReuseDetected:
                    return result = new("sign_in_failed");
                case SingleRedemption:
                    redeemed = true;
                    break;
            }

            return result = await sessions.IssueSessionForUserAsync(grant.UserId, id, grant.Client, ct) switch
            {
                AuthResponse auth => new DeviceReply("issued", Token: auth.Token, Email: auth.User.Email),
                UserNotFound => new DeviceReply("access_denied"),
                SystemStorageError => new DeviceReply("sign_in_failed"),
            };
        }
        finally
        {
            lock (_gate)
            {
                grant.Exchanging = false;
                grant.Failed = result?.Status == "sign_in_failed" || (redeemed && result is null);
                if (result?.Status is "issued" or "access_denied" or "expired_token")
                {
                    _devices.Remove(grant.Hash);
                }
            }
        }
    }

    private async ValueTask<DeviceReply> CheckRedemptionAsync(string hash, CancellationToken ct) =>
        await ledger.RedeemedAsync(RedemptionKind.DeviceCode, [hash], ct) switch
        {
            IReadOnlySet<string> recorded => new DeviceReply(recorded.Contains(hash) ? "sign_in_failed" : "unavailable"),
            SystemStorageError => new DeviceReply("unavailable"),
        };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            lock (_gate)
            {
                var now = time.GetUtcNow();
                foreach (var grant in _devices.Values.Where(g => g.Expires <= now).ToArray())
                {
                    _devices.Remove(grant.Hash);
                    _codes.Remove(grant.Code);
                }
            }
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
