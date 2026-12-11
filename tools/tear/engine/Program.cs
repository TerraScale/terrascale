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
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
