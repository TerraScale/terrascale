using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TerraScale.Tests;

internal sealed class StandIn : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    private readonly Func<string, string?> _answer;

    public StandIn(Func<string, string?> answer)
    {
        _answer = answer;
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public ConcurrentQueue<string> Heads { get; } = [];

    public void Dispose() => _listener.Dispose();

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = ServeAsync(await _listener.AcceptTcpClientAsync().ConfigureAwait(false));
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return;
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var connection = client;
        var stream = client.GetStream();
        var received = "";
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                int end;
                while ((end = received.IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0 || received.Length < end + 4 + LengthOf(received[..end]))
                {
                    var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }
                    received += Encoding.Latin1.GetString(buffer, 0, read);
                }
                var head = received[..end];
                received = received[(end + 4 + LengthOf(head))..];
                Heads.Enqueue(head);
                if (_answer(head.Split(' ')[1]) is not { } answer)
                {
                    return;
                }
                await stream.WriteAsync(Encoding.Latin1.GetBytes(answer)).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            return;
        }
    }

    private static int LengthOf(string head)
    {
        const string name = "Content-Length:";
        foreach (var line in head.Split("\r\n"))
        {
            if (line.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                return int.Parse(line[name.Length..], System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        return 0;
    }
}
