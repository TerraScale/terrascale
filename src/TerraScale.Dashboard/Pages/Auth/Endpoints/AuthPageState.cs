using TerraScale.Dashboard.Runtime;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

internal sealed record AuthPageState(string? Email = null, bool Sent = false, DashboardError? Error = null, AuthFieldErrors? Fields = null, EarlyCredentials Early = EarlyCredentials.Unknown, int AgeSeconds = 0)
{
    private const string Cookie = "ts_auth_result";

    public IResult Redirect(HttpContext context, string path, string next)
    {
        var id = Guid.NewGuid().ToString("N");
        var expires = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(5);
        var data = new AuthPageEnvelope(id, path, expires, this);
        var value = context.RequestServices.GetRequiredService<IAuthPageProtector>()
            .Protect(JsonSerializer.Serialize(data, AuthPageJson.Default.AuthPageEnvelope));
        if (value.Length > 3800)
        {
            return AuthRenderer.SeeOther(DashboardUrls.WithNext(path, next));
        }

        context.Response.Cookies.Append(Cookie, value, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = DashboardCookies.IsSecure(context),
            Path = path,
            Expires = expires,
            IsEssential = true,
        });
        return AuthRenderer.SeeOther(DashboardUrls.Append(DashboardUrls.WithNext(path, next), "result", id));
    }

    public static AuthPageState? Read(HttpContext context, string path)
    {
        var id = DashboardUrls.Query(context, "result");
        if (id.Length != 32 || DashboardCookies.Read(context, Cookie) is not { Length: <= 3800 } value
            || context.RequestServices.GetRequiredService<IAuthPageProtector>().Read(value) is not { } json)
        {
            return null;
        }

        var data = JsonSerializer.Deserialize(json, AuthPageJson.Default.AuthPageEnvelope);
        var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        return data is not null && data.Id == id && data.Path == path && data.Expires > now
            ? data.State with { AgeSeconds = Math.Max(0, (int)(now - data.Expires.AddMinutes(-5)).TotalSeconds) }
            : null;
    }
}

internal sealed record AuthPageEnvelope(string Id, string Path, DateTimeOffset Expires, AuthPageState State);

[JsonSerializable(typeof(AuthPageEnvelope))]
internal sealed partial class AuthPageJson : JsonSerializerContext;
