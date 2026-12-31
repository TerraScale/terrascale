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
                if (data.RootElement.ValueKind != JsonValueKind.Array) return AppResponse.Text(fallback).Cache(60);
                var regions = new List<string>();
                foreach (var row in data.RootElement.EnumerateArray())
                    if (row.ValueKind == JsonValueKind.Object &&
                        row.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.ValueEquals("healthy") &&
                        row.TryGetProperty("region", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is string code &&
                        code.Length is >= 3 and <= 12 && code.All(char.IsAsciiLetterOrDigit))
                        regions.Add(code.ToLowerInvariant());
                return AppResponse.Text(regions.Count == 0 ? fallback : string.Join(',', regions.Distinct())).Cache(60);
            }
            catch (JsonException) { Host.Log.Info("Region directory returned invalid JSON"); }
        }
        return AppResponse.Text(fallback).Cache(60);
    }
}
