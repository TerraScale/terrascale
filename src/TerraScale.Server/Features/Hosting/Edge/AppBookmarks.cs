using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Edge;

internal sealed class AppBookmarks
{
    private const int MaxDatabases = 8;
    private static readonly ConditionalWeakTable<AppInvocation, AppBookmarks> Writes = new();
    private readonly List<Entry> _entries = [];

    internal sealed record Entry(string Database, CausalBookmark Bookmark);

    internal IReadOnlyList<Entry> Entries => _entries;
    internal bool Changed { get; private set; }
    internal bool Clear { get; set; }

    internal static void Record(AppInvocation invocation, CommitBookmarkSlot slot, string database, DocumentEngine? committed = null)
    {
        if (slot.Resolve(database) is not { } bookmark
            && !CausalBookmark.TryParse(committed?.TryGetFormattedLocalBookmark(database), out bookmark))
        {
            return;
        }

        while (invocation.Caller is { } parent)
        {
            invocation = parent;
        }

        Writes.GetValue(invocation, static _ => new AppBookmarks()).Add(new Entry(database, bookmark));
    }

    internal static void Collect(HttpContext http, AppInvocation invocation)
    {
        if (!Writes.TryGetValue(invocation, out var writes))
        {
            return;
        }

        var state = http.Features.Get<AppBookmarks>() ?? new AppBookmarks();
        foreach (var entry in writes.Entries.Reverse())
        {
            state.Add(entry);
        }

        state.Changed = true;
        http.Features.Set(state);
    }

    internal static void Collect(HttpContext http, Entry entry)
    {
        var state = http.Features.Get<AppBookmarks>() ?? new AppBookmarks();
        state.Add(entry);
        state.Changed = true;
        http.Features.Set(state);
    }

    internal void Add(Entry entry)
    {
        _entries.RemoveAll(previous => previous.Database == entry.Database);
        _entries.Insert(0, entry);
        if (_entries.Count > MaxDatabases)
        {
            _entries.RemoveAt(MaxDatabases);
        }
    }
}

internal sealed class AppBookmarkCookie(
    ServerConfig config,
    HostingDatabase hosting,
    DocumentEngine engine,
    ReplicationCoordinator coordinator,
    PeerDiscovery peers,
    TimeProvider time) : IDisposable
{
    internal const string SecureName = "__Host-ts-app-bookmark";
    internal const string LocalName = "ts-local-app-bookmark";
    private const int MaxLength = 2048;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int Prefix = NonceSize + TagSize;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private readonly byte[] _key = HKDF.DeriveKey(HashAlgorithmName.SHA256, config.MasterKey, 32, info: "terrascale:app-bookmark:v1"u8.ToArray());

    private sealed record Payload(long Expires, AppBookmarks.Entry[] Entries);

    public void Dispose() => CryptographicOperations.ZeroMemory(_key);

    private static byte[] Scope(AppRouteMatch match) =>
        JsonSerializer.SerializeToUtf8Bytes(new[] { match.Key.ProjectId, match.Host, match.Tenant?.Id, match.PreviewVersion }, HostingJson.Options);

    internal void TrackHostRoute(HttpContext http, AppRouteMatch match)
    {
        var slot = http.Request.Path.StartsWithSegments("/_auth", StringComparison.Ordinal)
            ? coordinator.BeginCommitScope()
            : null;
        if (slot is null && http.Features.Get<AppBookmarks>() is null)
        {
            return;
        }

        http.Response.OnStarting(static state =>
        {
            var (cookies, context, route, commits) = ((AppBookmarkCookie, HttpContext, AppRouteMatch, CommitBookmarkSlot?))state;
            cookies.CompleteHostRoute(context, route, commits);
            return Task.CompletedTask;
        }, (this, http, match, slot));
    }

    private void CompleteHostRoute(HttpContext http, AppRouteMatch match, CommitBookmarkSlot? slot)
    {
        if (slot?.Resolve(hosting.DatabaseKey) is { } committed)
        {
            AppBookmarks.Collect(http, new AppBookmarks.Entry(hosting.DatabaseKey, committed));
        }

        if (http.Features.Get<AppBookmarks>() is { } state)
        {
            Write(http, match, state);
        }
    }

    internal async ValueTask ReadAsync(HttpContext http, AppRouteMatch match, CancellationToken cancellationToken)
    {
        var value = http.Request.Cookies[http.Request.IsHttps ? SecureName : LocalName];
        if (value is not { Length: > 0 and <= MaxLength })
        {
            return;
        }

        Payload? payload;
        try
        {
            var bytes = WebEncoders.Base64UrlDecode(value);
            if (bytes.Length <= Prefix || WebEncoders.Base64UrlEncode(bytes) != value)
            {
                return;
            }

            var plain = new byte[bytes.Length - Prefix];
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(bytes.AsSpan(0, NonceSize), bytes.AsSpan(Prefix), bytes.AsSpan(NonceSize, TagSize), plain, Scope(match));
            payload = JsonSerializer.Deserialize<Payload>(plain, HostingJson.Options);
        }
        catch (Exception error) when (error is FormatException or CryptographicException or JsonException)
        {
            return;
        }

        if (payload is null || payload.Expires <= time.GetUtcNow().ToUnixTimeMilliseconds())
        {
            return;
        }

        var state = new AppBookmarks();
        http.Features.Set(state);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var reached = await Task.WhenAll(payload.Entries.Select(entry => WaitAsync(entry, limit.Token))).ConfigureAwait(false);
            if (reached.All(static result => result))
            {
                foreach (var entry in payload.Entries.Reverse())
                {
                    state.Add(entry);
                }

                return;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        state.Clear = true;
    }

    private async Task<bool> WaitAsync(AppBookmarks.Entry entry, CancellationToken cancellationToken)
    {
        if (!peers.IsReachable(entry.Bookmark.OriginNode) || !coordinator.ShouldWaitForBookmark(entry.Database, entry.Bookmark))
        {
            return false;
        }

        if (await coordinator.WaitForBookmarkAsync(entry.Database, entry.Bookmark, cancellationToken).ConfigureAwait(false) is not BookmarkReached)
        {
            return false;
        }

        if (entry.Database == hosting.DatabaseKey && entry.Bookmark.OriginNode != engine.NodeId)
        {
            while (true)
            {
                var result = await engine.HasReachedBookmarkAsync(entry.Database, entry.Bookmark, cancellationToken).ConfigureAwait(false);
                if (result is not bool reached)
                {
                    return false;
                }

                if (reached)
                {
                    return true;
                }

                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
        }

        return true;
    }

    internal void Write(HttpContext http, AppRouteMatch match, AppBookmarks state)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        var secure = http.Request.IsHttps;
        var name = secure ? SecureName : LocalName;
        var options = new CookieOptions { HttpOnly = true, Secure = secure, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = Lifetime, IsEssential = true };
        if (state.Changed)
        {
            var expiry = time.GetUtcNow().Add(Lifetime).ToUnixTimeMilliseconds();
            for (var count = state.Entries.Count; count > 0; count--)
            {
                var plain = JsonSerializer.SerializeToUtf8Bytes(new Payload(expiry, state.Entries.Take(count).ToArray()), HostingJson.Options);
                if (plain.Length + Prefix > MaxLength * 3 / 4)
                {
                    continue;
                }

                var bytes = new byte[Prefix + plain.Length];
                RandomNumberGenerator.Fill(bytes.AsSpan(0, NonceSize));
                using var aes = new AesGcm(_key, TagSize);
                aes.Encrypt(bytes.AsSpan(0, NonceSize), plain, bytes.AsSpan(Prefix), bytes.AsSpan(NonceSize, TagSize), Scope(match));
                http.Response.Cookies.Append(name, WebEncoders.Base64UrlEncode(bytes), options);
                return;
            }
        }

        if (state.Clear)
        {
            options.MaxAge = TimeSpan.Zero;
            http.Response.Cookies.Delete(name, options);
        }
    }
}
