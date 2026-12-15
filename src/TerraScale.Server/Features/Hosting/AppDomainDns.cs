using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Features.Hosting;

internal static class AppDomainDns
{
    internal const string HttpClientName = "app-domain-dns";
    private const int MaxResponseBytes = 64 * 1024;
    private const int TxtType = 16;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly string[] Resolvers = ["https://cloudflare-dns.com/dns-query", "https://dns.google/resolve"];

    internal static AppDomainTxtLookup Create(IHttpClientFactory factory) => async (name, cancellationToken) =>
    {
        var lookups = Resolvers.Select(resolver => LookupAsync(factory, resolver, name, cancellationToken).AsTask()).ToArray();
        var results = await Task.WhenAll(lookups);
        HashSet<string>? common = null;
        foreach (var result in results)
        {
            if (result is not AppDomainTxtFound { Values: var values })
            {
                return result;
            }
            var challenges = values.Where(static value => value.StartsWith(AppDomainRules.ValuePrefix, StringComparison.Ordinal));
            if (common is null)
            {
                common = new HashSet<string>(challenges, StringComparer.Ordinal);
            }
            else if (!common.SetEquals(challenges))
            {
                return new AppDomainTxtFailed("The DNS resolvers disagree on the verification records. Wait for DNS to update and try again.");
            }
        }
        return new AppDomainTxtFound([.. common ?? []]);
    };

    private static async ValueTask<AppDomainTxtOutcome> LookupAsync(
        IHttpClientFactory factory, string resolver, string name, CancellationToken cancellationToken)
    {
        var host = new Uri(resolver).Host;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            using var client = factory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{resolver}?name={Uri.EscapeDataString(name)}&type=TXT");
            request.Headers.Accept.ParseAdd("application/dns-json");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return new AppDomainTxtFailed($"The DNS resolver {host} returned HTTP {(int)response.StatusCode}. Try again in a few minutes.");
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                {
                    return new AppDomainTxtFailed($"The DNS resolver {host} returned too many TXT records for {name}.");
                }
                buffer.Write(chunk, 0, read);
            }
            return Parse(buffer.ToArray(), host, name);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            return new AppDomainTxtFailed($"The DNS resolver {host} did not answer for {name}. Try again in a few minutes.");
        }
    }

    internal static AppDomainTxtOutcome Parse(byte[] body, string resolver, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (!root.TryGetProperty("Status", out var status) || status.ValueKind != JsonValueKind.Number)
            {
                return new AppDomainTxtFailed($"The DNS resolver {resolver} returned an unreadable answer for {name}.");
            }
            var code = status.GetInt32();
            if (code == 3)
            {
                return new AppDomainTxtFound([]);
            }
            if (code != 0)
            {
                return new AppDomainTxtFailed($"The DNS resolver {resolver} could not resolve {name} (DNS status {code}). Check the zone's DNSSEC and name server settings.");
            }
            var values = new List<string>();
            if (root.TryGetProperty("Answer", out var answers) && answers.ValueKind == JsonValueKind.Array)
            {
                foreach (var answer in answers.EnumerateArray())
                {
                    if (answer.ValueKind == JsonValueKind.Object
                        && answer.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() == TxtType
                        && answer.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String)
                    {
                        values.Add(Unquote(data.GetString()!));
                    }
                }
            }
            return new AppDomainTxtFound(values);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            return new AppDomainTxtFailed($"The DNS resolver {resolver} returned an unreadable answer for {name}.");
        }
    }

    internal static string Unquote(string data)
    {
        var text = data.Trim();
        if (text.Length == 0 || text[0] != '"')
        {
            return text;
        }
        var value = new StringBuilder(text.Length);
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (c == '\\' && quoted && i + 1 < text.Length)
            {
                value.Append(text[++i]);
            }
            else if (quoted)
            {
                value.Append(c);
            }
        }
        return value.ToString();
    }
}
