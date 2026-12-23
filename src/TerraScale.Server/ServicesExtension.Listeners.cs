using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace TerraScale.Server;

public static partial class ServicesExtension
{
    private static void ConfigureInternalListener(KestrelServerOptions options, string bind, int port)
    {
        if (string.Equals(bind, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            options.ListenLocalhost(port);
            return;
        }

        if (bind is "*" or "+" or "0.0.0.0")
        {
            options.ListenAnyIP(port);
            return;
        }

        var address = IPAddress.Parse(bind.Trim('[', ']'));
        options.Listen(address, port);
    }

    private static string[] CollectUnixSockets(ServerConfig config) =>
        (config.UnixSocket, config.UnixH2Socket) switch
        {
            ({ Length: > 0 } h1, { Length: > 0 } h2) => [h1, h2],
            ({ Length: > 0 } h1, _) => [h1],
            (_, { Length: > 0 } h2) => [h2],
            _ => [],
        };

    private static void PrepareUnixSocketPath(string socketPath)
    {
        if (Path.GetDirectoryName(socketPath) is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
        }

        if (Path.Exists(socketPath))
        {
            File.Delete(socketPath);
        }
    }
}
