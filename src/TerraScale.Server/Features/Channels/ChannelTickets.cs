using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Features.Channels;

public sealed record ChannelTicket(
    string ScopeKey,
    string ProjectId,
    string DatabaseId,
    string OwnerId,
    string Credential,
    DateTimeOffset ExpiresAt);

public sealed record ChannelTicketResponse(
    string Ticket,
    DateTimeOffset ExpiresAt,
    int ExpiresInSeconds,
    string Protocol);

public sealed class ChannelTicketStore
{
    public const string SubProtocol = "terrascale.v1";
    public const string TicketProtocolPrefix = "terrascale.ticket.";
    public const string TicketValuePrefix = "ts_ctk_";
    public const int TtlSeconds = 30;
    public const int MaxTickets = 16_384;
    public const int MaxTicketsPerProject = 256;

    private static readonly string[] ForbiddenQueryKeys = ["ticket", "token", "apikey", "api_key", "key", "authorization", "auth"];

    private readonly ConcurrentDictionary<string, ChannelTicket> _tickets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _projectCounts = new(StringComparer.Ordinal);
    private readonly Lock _sweepLock = new();
    private int _count;

    public ChannelTicketResponse? Issue(ChannelScope scope, string ownerId, string credential, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrEmpty(ownerId);
        ArgumentException.ThrowIfNullOrEmpty(credential);

        if (Volatile.Read(ref _count) >= MaxTickets || _projectCounts.GetValueOrDefault(scope.ProjectId) >= MaxTicketsPerProject)
        {
            SweepExpired(now);
        }

        if (Volatile.Read(ref _count) >= MaxTickets || _projectCounts.GetValueOrDefault(scope.ProjectId) >= MaxTicketsPerProject)
        {
            return null;
        }

        var raw = TicketValuePrefix + Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var key = HashTicket(raw);
        var expiresAt = now.AddSeconds(TtlSeconds);
        var entry = new ChannelTicket(scope.Key, scope.ProjectId, scope.DatabaseId, ownerId, credential, expiresAt);
        if (!_tickets.TryAdd(key, entry))
        {
            return null;
        }

        Interlocked.Increment(ref _count);
        _projectCounts.AddOrUpdate(scope.ProjectId, 1, static (_, c) => c + 1);
        return new ChannelTicketResponse(raw, expiresAt, TtlSeconds, SubProtocol);
    }

    public bool TryConsume(string rawTicket, DateTimeOffset now, out ChannelTicket? ticket)
    {
        ticket = null;
        if (!rawTicket.StartsWith(TicketValuePrefix, StringComparison.Ordinal) || rawTicket.Length < TicketValuePrefix.Length + 32 || rawTicket.Length > 128)
        {
            return false;
        }

        var key = HashTicket(rawTicket);
        if (!_tickets.TryRemove(key, out var found))
        {
            return false;
        }

        DecrementCounts(found.ProjectId);
        if (found.ExpiresAt <= now)
        {
            return false;
        }

        ticket = found;
        return true;
    }

    private void SweepExpired(DateTimeOffset now)
    {
        if (!_sweepLock.TryEnter())
        {
            return;
        }

        try
        {
            foreach (var pair in _tickets)
            {
                if (pair.Value.ExpiresAt <= now && _tickets.TryRemove(pair.Key, out var removed))
                {
                    DecrementCounts(removed.ProjectId);
                }
            }
        }
        finally
        {
            _sweepLock.Exit();
        }
    }

    private void DecrementCounts(string projectId)
    {
        Interlocked.Decrement(ref _count);
        _projectCounts.AddOrUpdate(projectId, 0, static (_, c) => c > 0 ? c - 1 : 0);
    }

    public static bool HasForbiddenQueryCredential(IQueryCollection query, out string matchedKey)
    {
        foreach (var name in query.Keys)
        {
            for (var i = 0; i < ForbiddenQueryKeys.Length; i++)
            {
                if (string.Equals(name, ForbiddenQueryKeys[i], StringComparison.OrdinalIgnoreCase))
                {
                    matchedKey = name;
                    return true;
                }
            }
        }

        matchedKey = string.Empty;
        return false;
    }

    public static bool TryExtractTicket(HttpRequest request, out string ticket, out bool offersSubProtocol)
    {
        ticket = string.Empty;
        offersSubProtocol = false;
        var found = false;
        foreach (var header in request.Headers.SecWebSocketProtocol)
        {
            if (string.IsNullOrEmpty(header))
            {
                continue;
            }

            foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(part, SubProtocol, StringComparison.Ordinal))
                {
                    offersSubProtocol = true;
                }
                else if (part.StartsWith(TicketProtocolPrefix, StringComparison.Ordinal))
                {
                    ticket = part[TicketProtocolPrefix.Length..];
                    found = true;
                }
            }
        }

        return found;
    }

    private static string HashTicket(string raw) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
