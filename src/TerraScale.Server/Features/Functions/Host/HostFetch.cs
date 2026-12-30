using System.Text.Json;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Functions.Egress;

namespace TerraScale.Server.Features.Functions.Host;

public sealed partial class FunctionHost
{
    public const long MaxRunnerFetchBytes = 4L * 1024 * 1024;

    private async ValueTask<HostCallResult> FetchAsync(JsonElement request, CancellationToken cancellationToken)
    {
        if (!context.TakeFetch())
        {
            return Blocked("fetch_limit", $"A function can make at most {HostContext.MaxFetches} fetches per invocation.");
        }

        var url = Text(request, "url");
        var method = Text(request, "method") ?? "GET";
        if (url is null)
        {
            return Blocked("invalid_url", "fetch needs a URL.");
        }

        var headers = new List<KeyValuePair<string, string>>();
        if (request.TryGetProperty("headers", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var pair in list.EnumerateArray())
            {
                if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2
                    && pair[0].ValueKind == JsonValueKind.String && pair[1].ValueKind == JsonValueKind.String)
                {
                    headers.Add(new(pair[0].GetString()!, pair[1].GetString()!));
                }
            }
        }

        ReadOnlyMemory<byte> body = ReadOnlyMemory<byte>.Empty;
        if (Text(request, "body") is { } encoded)
        {
            try
            {
                body = Convert.FromBase64String(encoded);
            }
            catch (FormatException)
            {
                return Blocked("invalid_body", "The fetch body is not valid base64.");
            }
        }

        if (body.Length > MaxRunnerFetchBytes)
        {
            return Blocked("request_too_large", $"the request body is larger than {MaxRunnerFetchBytes} bytes");
        }

        var redirect = Text(request, "redirect") is "manual" or "error" ? Text(request, "redirect")! : "follow";
        TimeSpan? timeout = Long(request, "timeoutMs") is { } ms and > 0 ? TimeSpan.FromMilliseconds(Math.Min(ms, 30_000)) : null;
        var added = new List<KeyValuePair<string, string>>
        {
            new("X-TerraScale-Function", $"{context.Function.Name}; invocation={context.InvocationId}"),
        };
        var maxResponseBytes = Math.Min(services.Fetch.Policy.MaxResponseBytes, MaxRunnerFetchBytes);
        var reserved = await services.Egress.ReserveAsync(context.ProjectId, context.Plan, body.Length, maxResponseBytes, cancellationToken);
        if (reserved is not EgressReservation reservation)
        {
            return reserved switch
            {
                EgressExhausted exhausted => Blocked("plan_limit_exceeded", exhausted.Message),
                StoreFailed => HostAnswers.Unavailable("Fetch egress could not be checked right now; try again shortly."),
                EgressReservation => HostAnswers.Unavailable("Fetch egress could not be checked right now; try again shortly."),
            };
        }

        using (reservation)
        {
            await context.FetchSlots.WaitAsync(cancellationToken);
            HostFetchOutcome outcome;
            try
            {
                outcome = await services.Fetch.SendAsync(
                    new HostFetchRequest(method, url, headers, body, timeout, context.Environment.AllowInsecureHttp, added, redirect, reservation.AllowedResponseBytes, reservation.ReservedBytes),
                    cancellationToken);
            }
            finally
            {
                context.FetchSlots.Release();
            }

            var bytes = outcome switch
            {
                HostFetchResponse response => response.BytesTransferred,
                HostFetchBlocked blocked => blocked.BytesTransferred,
                HostFetchTimedOut timedOut => timedOut.BytesTransferred,
                HostFetchFailed failed => failed.BytesTransferred,
            };
            if (bytes > 0)
            {
                context.Egress(bytes);
                context.EgressBilled(reservation.Complete(bytes));
            }

            switch (outcome)
            {
                case HostFetchResponse response:
                    return HostAnswers.Write(writer =>
                    {
                        writer.WriteString("kind", "response");
                        writer.WriteNumber("status", response.Status);
                        writer.WriteString("statusText", response.StatusText);
                        writer.WriteStartArray("headers");
                        foreach (var (name, value) in response.Headers)
                        {
                            writer.WriteStartArray();
                            writer.WriteStringValue(name);
                            writer.WriteStringValue(value);
                            writer.WriteEndArray();
                        }

                        writer.WriteEndArray();
                        writer.WriteString("body", Convert.ToBase64String(response.Body.Span));
                        writer.WriteString("url", response.Url);
                        writer.WriteBoolean("redirected", response.Redirected);
                    });
                case HostFetchBlocked blocked:
                    return Blocked(blocked.Code, blocked.Message);
                case HostFetchTimedOut timedOut:
                    return HostAnswers.Write(writer =>
                    {
                        writer.WriteString("kind", "timed_out");
                        writer.WriteString("message", $"The fetch did not finish within {timedOut.After.TotalSeconds:0} s.");
                    });
                case HostFetchFailed failed:
                    return HostAnswers.Write(writer =>
                    {
                        writer.WriteString("kind", "failed");
                        writer.WriteString("message", failed.Message);
                    });
            }
        }

        return HostAnswers.Write(writer => writer.WriteString("kind", "failed"));
    }

    private static HostCallResult Blocked(string code, string message) => HostAnswers.Write(writer =>
    {
        writer.WriteString("kind", "blocked");
        writer.WriteString("code", code);
        writer.WriteString("message", message);
    });
}
