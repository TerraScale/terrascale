using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using TerraScale.Server.Features.Replication;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

if (!OperatingSystem.IsLinux() || !QuicListener.IsSupported || !QuicConnection.IsSupported)
{
    throw new PlatformNotSupportedException("Requires Linux and libmsquic.");
}

var frames = new List<(byte[] Push, byte[] Ack)>();
if (args.Length != 0)
{
    using var input = File.OpenRead(args[0]);
    using var reader = new BinaryReader(input);
    while (input.Position < input.Length)
    {
        frames.Add((ReadBody(reader, PushStream.MaxPushBytes), ReadBody(reader, PushStream.MaxAckBytes)));
    }
}
else
{
    frames.Add((new byte[324], new byte[75]));
    frames.Add((new byte[341], new byte[75]));
}

if (frames.Count == 0) { throw new InvalidDataException("Missing frames."); }
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
var names = new SubjectAlternativeNameBuilder();
names.AddDnsName("localhost");
request.CertificateExtensions.Add(names.Build());
var now = TimeProvider.System.GetUtcNow();
using var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
var protocol = new SslApplicationProtocol(PushStream.Protocol);
var clientTls = new SslClientAuthenticationOptions
{
    ApplicationProtocols = [protocol],
    TargetHost = "localhost",
    EnabledSslProtocols = SslProtocols.Tls13,
    RemoteCertificateValidationCallback = (_, remote, _, _) => certificate.Equals(remote),
};
var serverTls = new SslServerAuthenticationOptions
{
    ApplicationProtocols = [protocol],
    ServerCertificate = certificate,
    EnabledSslProtocols = SslProtocols.Tls13,
};
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8), TimeProvider.System);
var token = deadline.Token;
var lanes = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 1;
ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lanes);
ArgumentOutOfRangeException.ThrowIfGreaterThan(lanes, 16);
var modes = new[] { "tcp", "tls", "quic" };
for (var round = 0; round < 3; round++)
{
    for (var i = 0; i < modes.Length; i++)
    {
        var mode = modes[(round + i) % modes.Length];
        var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
        if (mode == "quic")
        {
            await using var listener = await QuicListener.ListenAsync(new QuicListenerOptions
            {
                ListenEndPoint = endpoint,
                ApplicationProtocols = [protocol],
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = serverTls,
                    DefaultStreamErrorCode = 1,
                    DefaultCloseErrorCode = 0,
                    MaxInboundBidirectionalStreams = lanes,
                }),
            }, token);
            var accepting = listener.AcceptConnectionAsync(token);
            await using var client = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
            {
                RemoteEndPoint = listener.LocalEndPoint,
                ClientAuthenticationOptions = clientTls,
                DefaultStreamErrorCode = 1,
                DefaultCloseErrorCode = 0,
            }, token);
            await using var server = await accepting;
            var pairs = new List<(Stream Client, Stream Server)>();
            try
            {
                for (var lane = 0; lane < lanes; lane++)
                {
                    var outgoing = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token);
                    await outgoing.WriteAsync(new byte[1], token);
                    var incoming = await server.AcceptInboundStreamAsync(token);
                    await incoming.ReadExactlyAsync(new byte[1], token);
                    pairs.Add((outgoing, incoming));
                }

                await MeasureAsync(mode, round, pairs);
            }
            finally
            {
                foreach (var pair in pairs)
                {
                    await pair.Client.DisposeAsync();
                    await pair.Server.DisposeAsync();
                }
            }

            await client.CloseAsync(0, token);
        }
        else
        {
            using var listener = new TcpListener(endpoint);
            listener.Start();
            var sockets = new List<TcpClient>();
            var pairs = new List<(Stream Client, Stream Server)>();
            try
            {
                for (var lane = 0; lane < lanes; lane++)
                {
                    var client = new TcpClient { NoDelay = true };
                    sockets.Add(client);
                    await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
                    var server = await listener.AcceptTcpClientAsync(token);
                    sockets.Add(server);
                    server.NoDelay = true;
                    if (mode == "tcp")
                    {
                        pairs.Add((client.GetStream(), server.GetStream()));
                    }
                    else
                    {
                        var outgoing = new SslStream(client.GetStream());
                        var incoming = new SslStream(server.GetStream());
                        pairs.Add((outgoing, incoming));
                        await Task.WhenAll(outgoing.AuthenticateAsClientAsync(clientTls, token), incoming.AuthenticateAsServerAsync(serverTls, token));
                    }
                }

                await MeasureAsync(mode, round, pairs);
            }
            finally
            {
                foreach (var pair in pairs)
                {
                    await pair.Client.DisposeAsync();
                    await pair.Server.DisposeAsync();
                }

                foreach (var socket in sockets) { socket.Dispose(); }
            }
        }
    }
}

async Task MeasureAsync(string mode, int round, List<(Stream Client, Stream Server)> pairs)
{
    var perLane = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 48;
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(perLane);
    var count = checked(perLane * lanes);
    var samples = new double[count];
    using var process = Process.GetCurrentProcess();
    async Task ExchangeAsync(int lane, int iterations, bool record)
    {
        var (client, server) = pairs[lane];
        var buffer = new byte[PushStream.MaxPushBytes];
        for (var i = 0; i < iterations; i++)
        {
            var index = lane * iterations + i;
            var (push, ack) = frames[index % frames.Count];
            var time = Stopwatch.GetTimestamp();
            await PushStream.WriteAsync(client, push.Length, push, token);
            await VerifyAsync(server, push, buffer, token);
            await PushStream.WriteAsync(server, ack.Length, ack, token);
            await VerifyAsync(client, ack, buffer, token);
            if (record) { samples[index] = Stopwatch.GetElapsedTime(time).TotalMilliseconds; }
        }
    }

    var indices = Enumerable.Range(0, lanes).ToArray();
    await Task.WhenAll(indices.Select(lane => ExchangeAsync(lane, 6, false)));
    await Task.Delay(200, token);
    var start = Counters();
    var cpu = process.TotalProcessorTime;
    var started = Stopwatch.GetTimestamp();
    await Task.WhenAll(indices.Select(lane => ExchangeAsync(lane, perLane, true)));
    var perSecond = count / Stopwatch.GetElapsedTime(started).TotalSeconds;
    var cpuUs = (process.TotalProcessorTime - cpu).TotalMicroseconds / count;
    await Task.Delay(200, token);
    var end = Counters();
    Array.Sort(samples);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        mode, round, lanes, count, perSecond, cpuUs, bytes = (double)(end.Bytes - start.Bytes) / count,
        packets = end.Packets - start.Packets, p50 = samples[(count - 1) / 2],
        p95 = samples[(int)Math.Ceiling(count * 0.95) - 1], mean = samples.Average(),
    }));
}

static (long Bytes, long Packets) Counters()
{
    var parts = File.ReadLines("/proc/net/dev").Single(line => line.TrimStart().StartsWith("lo:", StringComparison.Ordinal))
        .Split(' ', StringSplitOptions.RemoveEmptyEntries);
    return (long.Parse(parts[9], CultureInfo.InvariantCulture), long.Parse(parts[10], CultureInfo.InvariantCulture));
}

static byte[] ReadBody(BinaryReader reader, int max)
{
    var length = reader.ReadInt32();
    if (length <= 0 || length > max) { throw new InvalidDataException("Invalid frame size."); }
    var body = reader.ReadBytes(length);
    if (body.Length != length) { throw new EndOfStreamException(); }
    return body;
}

static async Task VerifyAsync(Stream source, byte[] expected, byte[] buffer, CancellationToken token)
{
    var length = await PushStream.ReadAsync(source, buffer, token);
    if (length != expected.Length) { throw new InvalidDataException("Frame size mismatch."); }
    await source.ReadExactlyAsync(buffer.AsMemory(0, length), token);
    if (!buffer.AsSpan(0, length).SequenceEqual(expected)) { throw new InvalidDataException("Frame data mismatch."); }
}
