using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed record SmtpReply(int Code, IReadOnlyList<string> Lines)
{
    public static readonly SmtpReply Closed = new(0, ["connection closed by server"]);

    public string Summary => $"{Code.ToString(CultureInfo.InvariantCulture)} {string.Join(" ", Lines)}".Trim();

    public bool Advertises(string keyword) =>
        Lines.Skip(1).Any(line => Keyword(line).Equals(keyword, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<string> AuthMechanisms() =>
        [.. Lines.Skip(1)
            .Where(static line => Keyword(line).Equals("AUTH", StringComparison.OrdinalIgnoreCase))
            .SelectMany(static line => line[4..].Split([' ', '='], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(static mechanism => mechanism.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)];

    private static string Keyword(string line)
    {
        var end = line.AsSpan().IndexOfAny(' ', '=');
        return end < 0 ? line : line[..end];
    }
}

public sealed class SmtpSession : IAsyncDisposable
{
    private const int MaxLineBytes = 4096;
    private const int MaxReplyLines = 64;

    private readonly TcpClient _client;
    private readonly string _host;
    private readonly CancellationTokenSource _timeout;
    private readonly TimeSpan _stepTimeout;
    private readonly byte[] _buffer = new byte[MaxLineBytes];
    private Stream _stream;
    private int _start;
    private int _end;

    private SmtpSession(TcpClient client, string host, CancellationTokenSource timeout, TimeSpan stepTimeout)
    {
        _client = client;
        _host = host;
        _timeout = timeout;
        _stepTimeout = stepTimeout;
        _stream = client.GetStream();
    }

    public bool IsEncrypted => _stream is SslStream;

    public static async Task<SmtpSession> ConnectAsync(
        string host,
        int port,
        bool implicitTls,
        CancellationTokenSource timeout,
        TimeSpan stepTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(timeout);
        var client = new TcpClient { NoDelay = true };
        try
        {
            timeout.CancelAfter(stepTimeout);
            await client.ConnectAsync(host, port, cancellationToken);
            var session = new SmtpSession(client, host, timeout, stepTimeout);
            if (implicitTls)
            {
                await session.UpgradeAsync(cancellationToken);
            }

            return session;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task UpgradeAsync(CancellationToken cancellationToken)
    {
        _timeout.CancelAfter(_stepTimeout);
        var ssl = new SslStream(_stream, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = _host }, cancellationToken);
        }
        catch
        {
            await ssl.DisposeAsync();
            throw;
        }

        _stream = ssl;
        _start = 0;
        _end = 0;
    }

    public async Task<SmtpReply> CommandAsync(string line, CancellationToken cancellationToken)
    {
        await WriteAsync(line + "\r\n", cancellationToken);
        return await ReadReplyAsync(cancellationToken);
    }

    public async Task<SmtpReply> SendDataAsync(string message, CancellationToken cancellationToken)
    {
        await WriteAsync(MailMime.DotStuff(message) + ".\r\n", cancellationToken);
        return await ReadReplyAsync(cancellationToken);
    }

    public async Task<SmtpReply> ReadReplyAsync(CancellationToken cancellationToken)
    {
        _timeout.CancelAfter(_stepTimeout);
        var lines = new List<string>();
        var code = 0;
        while (lines.Count < MaxReplyLines)
        {
            if (await ReadLineAsync(cancellationToken) is not { } line)
            {
                return SmtpReply.Closed;
            }

            if (line.Length < 3 || !int.TryParse(line.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var lineCode))
            {
                return new SmtpReply(0, [$"malformed reply: {Truncate(line)}"]);
            }

            if (code != 0 && lineCode != code)
            {
                return new SmtpReply(0, ["inconsistent multiline reply"]);
            }

            code = lineCode;
            lines.Add(line.Length > 4 ? line[4..] : string.Empty);
            if (line.Length == 3 || line[3] == ' ')
            {
                return new SmtpReply(code, lines);
            }

            if (line[3] != '-')
            {
                return new SmtpReply(0, [$"malformed reply: {Truncate(line)}"]);
            }
        }

        return new SmtpReply(0, ["reply has too many lines"]);
    }

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync();
        _client.Dispose();
    }

    private async Task WriteAsync(string text, CancellationToken cancellationToken)
    {
        _timeout.CancelAfter(_stepTimeout);
        await _stream.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken);
        await _stream.FlushAsync(cancellationToken);
    }

    private async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (newline >= 0)
            {
                var length = newline - _start;
                if (length > 0 && _buffer[newline - 1] == (byte)'\r')
                {
                    length--;
                }

                var line = Encoding.UTF8.GetString(_buffer, _start, length);
                _start = newline + 1;
                return line;
            }

            if (_start > 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }

            if (_end == _buffer.Length)
            {
                return null;
            }

            var read = await _stream.ReadAsync(_buffer.AsMemory(_end), cancellationToken);
            if (read == 0)
            {
                return null;
            }

            _end += read;
        }
    }

    private static string Truncate(string line)
    {
        var sanitized = MailHeaders.Sanitize(line, null);
        return sanitized.Length > 120 ? sanitized[..120] : sanitized;
    }
}
