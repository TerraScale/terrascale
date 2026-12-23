using System.Net;
using System.Net.Sockets;

namespace TerraScale.Sandbox;

public sealed class ProbeTargets : IDisposable
{
    private readonly Socket tcp;
    private readonly Socket unix;
    private readonly Socket @abstract;

    private ProbeTargets(string folder)
    {
        Folder = folder;
        DataFile = Path.Combine(folder, "data", "store.db");
        KeyFile = Path.Combine(folder, "keys", "node.key");
        UnixPath = Path.Combine(folder, "server.sock");
        AbstractName = "\0ts-sandbox-probe-" + Environment.ProcessId;
        Directory.CreateDirectory(Path.GetDirectoryName(DataFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
        File.WriteAllText(DataFile, "documents");
        File.WriteAllText(KeyFile, "secret key");
        tcp = Listen(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp), new IPEndPoint(IPAddress.Loopback, 0));
        TcpPort = ((IPEndPoint)tcp.LocalEndPoint!).Port;
        unix = Listen(new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified), new UnixDomainSocketEndPoint(UnixPath));
        @abstract = Listen(new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified), new UnixDomainSocketEndPoint(AbstractName));
    }

    public string Folder { get; }

    public string DataFile { get; }

    public string KeyFile { get; }

    public string UnixPath { get; }

    public string AbstractName { get; }

    public int TcpPort { get; }

    public static ProbeTargets Create() =>
        new(Path.Combine(Path.GetTempPath(), "ts-sandbox-probe-" + Environment.ProcessId));

    public void Dispose()
    {
        tcp.Dispose();
        unix.Dispose();
        @abstract.Dispose();
    }

    private static Socket Listen(Socket socket, EndPoint endPoint)
    {
        socket.Bind(endPoint);
        socket.Listen(4);
        return socket;
    }
}
