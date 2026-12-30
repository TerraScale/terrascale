using System.Text;
using System.Text.Json;

namespace TerraScale.Guest;

public sealed class FetchRequest(string url)
{
    private readonly List<HeaderPair> headers = [];
    private readonly List<HeaderPair> secretHeaders = [];

    public string Url { get; } = url;
    public string Method { get; private set; } = "GET";
    public int? TimeoutMs { get; private set; }
    public string? ClientCertificate { get; private set; }
    public ReadOnlyMemory<byte> Body { get; private set; } = ReadOnlyMemory<byte>.Empty;
    public IReadOnlyList<HeaderPair> Headers => headers;
    public IReadOnlyList<HeaderPair> SecretHeaders => secretHeaders;

    public FetchRequest WithMethod(string method)
    {
        Method = method;
        return this;
    }

    public FetchRequest WithHeader(string name, string value)
    {
        headers.Add(new HeaderPair(name, value));
        return this;
    }

    public FetchRequest WithSecretHeader(string name, string template)
    {
        secretHeaders.Add(new HeaderPair(name, template));
        return this;
    }

    public FetchRequest WithTimeoutMs(int milliseconds)
    {
        TimeoutMs = milliseconds;
        return this;
    }

    public FetchRequest WithClientCertificate(string secretName)
    {
        ClientCertificate = secretName;
        return this;
    }

    public FetchRequest WithBody(ReadOnlyMemory<byte> body)
    {
        Body = body;
        return this;
    }

    public FetchRequest WithTextBody(string text, string contentType = "text/plain; charset=utf-8") =>
        WithHeader("content-type", contentType).WithBody(Encoding.UTF8.GetBytes(text));

    public FetchRequest WithJsonBody(Action<Utf8JsonWriter> write) =>
        WithHeader("content-type", "application/json; charset=utf-8").WithBody(GuestJson.WriteBytes(write));
}

public sealed record FetchResponse(int Status, IReadOnlyList<HeaderPair> Headers, byte[] Body)
{
    public string BodyText => Body.Length == 0 ? "" : Encoding.UTF8.GetString(Body);

    public string? Header(string name)
    {
        for (var i = 0; i < Headers.Count; i++)
        {
            if (string.Equals(Headers[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return Headers[i].Value;
            }
        }

        return null;
    }
}

public readonly union FetchResult(FetchResponse, HostError);

public sealed class HttpFetchClient
{
    public FetchResult Send(FetchRequest request)
    {
        return GuestAbi.Call(HostModule.HttpFetch, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "fetch");
            w.WriteString("url", request.Url);
            w.WriteString("method", request.Method);
            if (request.Headers.Count > 0)
            {
                w.WriteStartArray("headers");
                for (var i = 0; i < request.Headers.Count; i++)
                {
                    w.WriteStartArray();
                    w.WriteStringValue(request.Headers[i].Name);
                    w.WriteStringValue(request.Headers[i].Value);
                    w.WriteEndArray();
                }

                w.WriteEndArray();
            }

            if (request.SecretHeaders.Count > 0)
            {
                w.WriteStartArray("secretHeaders");
                for (var i = 0; i < request.SecretHeaders.Count; i++)
                {
                    w.WriteStartArray();
                    w.WriteStringValue(request.SecretHeaders[i].Name);
                    w.WriteStringValue(request.SecretHeaders[i].Value);
                    w.WriteEndArray();
                }

                w.WriteEndArray();
            }

            if (request.TimeoutMs is { } ms)
            {
                w.WriteNumber("timeoutMs", ms);
            }

            if (request.ClientCertificate is not null)
            {
                w.WriteString("clientCertificate", request.ClientCertificate);
            }

            w.WriteEndObject();
        }, request.Body.Span) switch
        {
            HostRawOk ok => ParseResponse(ok.Result, ok.Body),
            HostError err => err,
        };
    }

    public FetchResult Get(string url) => Send(new FetchRequest(url));

    private static FetchResponse ParseResponse(JsonElement el, ReadOnlyMemory<byte> body)
    {
        var headers = new List<HeaderPair>();
        if (el.TryGetProperty("headers", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var pair in arr.EnumerateArray())
            {
                if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2)
                {
                    headers.Add(new HeaderPair(pair[0].GetString() ?? "", pair[1].GetString() ?? ""));
                }
            }
        }

        return new FetchResponse(GuestJson.GetInt32(el, "status"), headers, body.ToArray());
    }
}
