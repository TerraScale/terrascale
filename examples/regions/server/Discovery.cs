using System.Text.Json;
using TerraScale.Guest;

public static partial class App
{
    static AppResponse Discover()
    {
        const string fallback = "gru,fra,sjc";
        if (Host.HttpFetch.Send(new FetchRequest("https://terrascale.tech/regions").WithTimeoutMs(2000)) is FetchResponse { Status: 200 } result)
        {
            try
            {
                using var data = JsonDocument.Parse(result.Body);
                var regions = new List<string>();
                foreach (var row in data.RootElement.EnumerateArray())
                    if (row.TryGetProperty("region", out var value) && value.GetString() is string code &&
                        code.Length is >= 3 and <= 12 && code.All(char.IsAsciiLetterOrDigit))
                        regions.Add(code);
                return AppResponse.Text(string.Join(',', regions)).Cache(60);
            }
            catch (Exception) {}
        }
        return AppResponse.Text(fallback).Cache(60);
    }
}
