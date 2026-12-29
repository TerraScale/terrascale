using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace TerraScale.Hosting;

public sealed partial class AppWeb
{
    private const int MaxProtocolBody = 8192;

    private async Task<bool> ProtocolAsync(HttpContext context, AppKey key, string token, CancellationToken ct)
    {
        var request = context.Request;
        var route = request.Path.Value switch
        {
            "/_auth/.well-known/openid-configuration" => "discovery",
            "/_auth/jwks" => "jwks",
            "/_auth/authorize" => "authorize",
            "/_auth/token" => "token",
            "/_auth/userinfo" => "userinfo",
            "/_auth/revoke" => "revoke",
            "/_auth/introspect" => "introspect",
            _ => null,
        };
        if (route is null || request.PathBase.HasValue || !auth.IsIssuerHost(key, request.Host.Host))
        {
            return false;
        }

        var enabled = await releases.GetCurrentAsync(key, ct) switch
        {
            AppReleaseLookupEntry => await auth.EnabledAsync(key, ct),
            HostingError { Status: 404 } => false,
            HostingError => null,
        };
        if (enabled is not true)
        {
            await (enabled is null ? ErrorAsync(context, HostingError.Storage()) : ErrorAsync(context, HostingError.Missing()));
            return true;
        }

        var get = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        var post = HttpMethods.IsPost(request.Method);
        await ((route, get, post) switch
        {
            ("discovery", true, _) => PublicJsonAsync(context, auth.Discovery(key)),
            ("jwks", true, _) => JwksAsync(context, key, ct),
            ("authorize", true, _) => AuthorizeAsync(context, key, token, ct),
            ("userinfo", _, _) when get || post => UserInfoAsync(context, key, ct),
            ("token" or "revoke" or "introspect", _, true) => ClientRequestAsync(context, key, route, ct),
            _ => ErrorAsync(context, new HostingError(405, "method_not_allowed", "That method is not allowed here.")),
        });
        return true;
    }

    private async Task JwksAsync(HttpContext context, AppKey key, CancellationToken ct) =>
        await (await auth.JwksAsync(key, ct) switch
        {
            AuthJwks jwks => PublicJsonAsync(context, jwks.Values),
            HostingError error => ErrorAsync(context, error),
        });

    private async Task AuthorizeAsync(HttpContext context, AppKey key, string token, CancellationToken ct)
    {
        var outcome = await auth.AuthorizeAsync(key, context.Request.Query, token, ct);
        await (outcome switch
        {
            AuthorizeRedirect redirect => FoundAsync(context, redirect.Location),
            AuthorizeLogin login => FoundAsync(context, login.Location),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task UserInfoAsync(HttpContext context, AppKey key, CancellationToken ct)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var bearer = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
        var outcome = await auth.UserInfoAsync(key, bearer, ct);
        await (outcome switch
        {
            AuthClaims claims => ProtocolJsonAsync(context, 200, claims.Values),
            AuthProtocolError error => ProtocolErrorAsync(context, error, bearer: true),
        });
    }

    private async Task ClientRequestAsync(HttpContext context, AppKey key, string route, CancellationToken ct)
    {
        var request = context.Request;
        if (request.ContentLength is > MaxProtocolBody
            || request.ContentType?.Split(';', 2)[0].Trim() != "application/x-www-form-urlencoded")
        {
            await ProtocolErrorAsync(context, new AuthProtocolError(400, "invalid_request", "Send an application/x-www-form-urlencoded body up to 8 KiB."));
            return;
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(new Microsoft.AspNetCore.Http.Features.FormOptions
            {
                BufferBody = false,
                ValueCountLimit = 32,
                KeyLengthLimit = 64,
                ValueLengthLimit = MaxProtocolBody,
            }, ct);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or BadHttpRequestException)
        {
            await ProtocolErrorAsync(context, new AuthProtocolError(400, "invalid_request", "The form body is malformed."));
            return;
        }

        if (ReadClient(request, form) is not (string clientId, string secret))
        {
            await ProtocolErrorAsync(context, new AuthProtocolError(401, "invalid_client", "Authenticate with client_secret_basic or client_secret_post."));
            return;
        }

        var client = await auth.AuthenticateClientAsync(key, clientId, secret, ct);
        if (client is not AuthenticatedClient caller)
        {
            await (client switch
            {
                AuthProtocolError error => ProtocolErrorAsync(context, error),
                AuthenticatedClient => Task.CompletedTask,
            });
            return;
        }

        var tokenValue = form["token"].Count == 1 ? form["token"][0] : null;
        await (route switch
        {
            "token" => await auth.ExchangeAsync(key, caller, form, ct) switch
            {
                AuthClaims claims => ProtocolJsonAsync(context, 200, claims.Values),
                AuthProtocolError error => ProtocolErrorAsync(context, error),
            },
            "introspect" => ProtocolJsonAsync(context, 200, (await auth.IntrospectAsync(key, caller, tokenValue, ct)).Values),
            _ => await auth.RevokeAsync(key, caller, tokenValue, ct) switch
            {
                HostingSuccess => ProtocolJsonAsync(context, 200, new Dictionary<string, object>(StringComparer.Ordinal)),
                HostingError => ProtocolErrorAsync(context, new AuthProtocolError(503, "temporarily_unavailable", "Try again.")),
            },
        });
    }

    private static (string Id, string Secret)? ReadClient(HttpRequest request, IFormCollection form)
    {
        var header = request.Headers.Authorization.ToString();
        var posted = form.ContainsKey("client_id") || form.ContainsKey("client_secret");
        if (header.Length == 0)
        {
            return posted && form["client_id"].Count == 1 && form["client_secret"].Count == 1
                ? (form["client_id"][0] ?? "", form["client_secret"][0] ?? "")
                : null;
        }

        if (!AuthenticationHeaderValue.TryParse(header, out var parsed) || !string.Equals(parsed.Scheme, "Basic", StringComparison.OrdinalIgnoreCase)
            || parsed.Parameter is not { Length: > 0 and <= 1024 } encoded || form.ContainsKey("client_secret"))
        {
            return null;
        }

        try
        {
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            var colon = pair.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                return null;
            }

            var id = Uri.UnescapeDataString(pair[..colon].Replace('+', ' '));
            return form["client_id"].Count switch
            {
                0 => (id, Uri.UnescapeDataString(pair[(colon + 1)..].Replace('+', ' '))),
                1 when form["client_id"][0] == id => (id, Uri.UnescapeDataString(pair[(colon + 1)..].Replace('+', ' '))),
                _ => null,
            };
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static Task FoundAsync(HttpContext context, string location)
    {
        context.Response.StatusCode = StatusCodes.Status302Found;
        context.Response.Headers.Location = location;
        return Task.CompletedTask;
    }

    private static Task PublicJsonAsync(HttpContext context, object value)
    {
        context.Response.Headers.CacheControl = "public, max-age=300";
        context.Response.Headers["Access-Control-Allow-Origin"] = "*";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "cross-origin";
        return Results.Json(value, HostingJson.Options).ExecuteAsync(context);
    }

    private static Task ProtocolJsonAsync(HttpContext context, int status, object value)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        return Results.Json(value, HostingJson.Options, statusCode: status).ExecuteAsync(context);
    }

    private static Task ProtocolErrorAsync(HttpContext context, AuthProtocolError error, bool bearer = false)
    {
        if (error.Status == 401)
        {
            context.Response.Headers.WWWAuthenticate = bearer
                ? $"Bearer error=\"{error.Error}\", error_description=\"{error.Description}\""
                : "Basic realm=\"terrascale-app-auth\"";
        }

        return ProtocolJsonAsync(context, error.Status, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["error"] = error.Error,
            ["error_description"] = error.Description,
        });
    }
}
