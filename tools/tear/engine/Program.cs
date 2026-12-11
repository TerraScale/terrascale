namespace TerraScale.TearHost;

public static class Program
{
    public static async Task<int> Main()
    {
        try
        {
            await HostServer.ServeAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is ProtocolErrorException or System.Net.Sockets.SocketException
            or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
