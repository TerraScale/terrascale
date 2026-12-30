using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public sealed record ChannelTicket(string ScopeKey, string Credential, DateTimeOffset ExpiresAt);

public sealed record ChannelTicketResponse(
    string Ticket,
    DateTimeOffset ExpiresAt,
    int ExpiresInSeconds,
    string Protocol);

public sealed class ChannelTicketStore(CryptoService crypto, TimeProvider time)
{
    public const string SubProtocol = "terrascale.v1";
    public const string TicketProtocolPrefix = "terrascale.ticket.";
    public const string TicketValuePrefix = "ts_ctk_";
    public const int TtlSeconds = 30;
    private const int MaxUsedTickets = 65_536;
    private const int MaxTicketLength = 12_288;
    private const int HeaderSize = sizeof(long) + sizeof(ushort);

    private static readonly string[] ForbiddenQueryKeys = ["ticket", "token", "apikey", "api_key", "key", "authorization", "auth"];

    private readonly ConcurrentDictionary<string, long> _used = new(StringComparer.Ordinal);
    private readonly Lock _sweepLock = new();

    public ChannelTicketResponse Issue(string scopeKey, string credential)
    {
        ArgumentException.ThrowIfNullOrEmpty(scopeKey);
        ArgumentException.ThrowIfNullOrEmpty(credential);
        var expiresAt = time.GetUtcNow().AddSeconds(TtlSeconds);
        var scopeLength = Encoding.UTF8.GetByteCount(scopeKey);
        var payload = new byte[HeaderSize + scopeLength + Encoding.UTF8.GetByteCount(credential)];
        BinaryPrimitives.WriteInt64LittleEndian(payload, expiresAt.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(sizeof(long)), checked((ushort)scopeLength));
        Encoding.UTF8.GetBytes(scopeKey, payload.AsSpan(HeaderSize));
        Encoding.UTF8.GetBytes(credential, payload.AsSpan(HeaderSize + scopeLength));
        var ticket = TicketValuePrefix + crypto.SealChannelTicket(payload);
        CryptographicOperations.ZeroMemory(payload);
        return new ChannelTicketResponse(ticket, expiresAt, TtlSeconds, SubProtocol);
    }

    public ChannelTicket? Consume(string rawTicket)
    {
        if (rawTicket.Length > MaxTicketLength
            || !rawTicket.StartsWith(TicketValuePrefix, StringComparison.Ordinal)
            || crypto.OpenChannelTicket(rawTicket[TicketValuePrefix.Length..]) is not { } payload
            || payload.Length <= HeaderSize)
        {
            return null;
        }

        var expires = BinaryPrimitives.ReadInt64LittleEndian(payload);
        var scopeLength = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(sizeof(long)));
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        if (expires <= now || payload.Length <= HeaderSize + scopeLength)
        {
            return null;
        }

        if (_used.Count >= MaxUsedTickets)
        {
            Sweep(now);
            if (_used.Count >= MaxUsedTickets) { return null; }
        }

        if (!_used.TryAdd(Convert.ToHexStringLower(SHA256.HashData(payload)), expires))
        {
            return null;
        }

        return new ChannelTicket(
            Encoding.UTF8.GetString(payload, HeaderSize, scopeLength),
            Encoding.UTF8.GetString(payload, HeaderSize + scopeLength, payload.Length - HeaderSize - scopeLength),
            DateTimeOffset.FromUnixTimeMilliseconds(expires));
    }

    private void Sweep(long now)
    {
        if (!_sweepLock.TryEnter()) { return; }
        try
        {
            foreach (var pair in _used)
            {
                if (pair.Value <= now) { _used.TryRemove(pair); }
            }
        }
        finally
        {
            _sweepLock.Exit();
        }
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
}
