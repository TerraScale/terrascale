using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components;
using TerraScale.Ui.Runtime;

namespace TerraScale.Hosting;

public sealed partial class AppWeb
{
    public const string HttpsSessionCookie = "__Host-ts-app";
    public const string LocalSessionCookie = "ts-local-app";

    public static string SessionCookieName(bool isHttps) =>
        isHttps ? HttpsSessionCookie : LocalSessionCookie;

    private static string CookieName(HttpRequest request) => SessionCookieName(request.IsHttps);

    private static string Mount(HttpRequest request) => request.PathBase.ToUriComponent();

    private static string Mounted(HttpRequest request, string url) =>
        url is ['/', not ('/' or '\\'), ..] or ['/'] ? Mount(request) + url : url;

    private async Task AccountAsync(HttpContext context, AppKey key, string token, AppTenant? tenant, CancellationToken ct)
    {
        var request = context.Request;
        var mode = request.Path.Value is { Length: >= 7 } path ? path[7..] : "";
        if (mode is not ("login" or "register" or "logout"))
        {
            await ErrorAsync(context, HostingError.Missing());
            return;
        }

        var url = request.Query["page"].ToString();
        if (!AppUrlRules.IsPageUrl(url) || !RedirectHttpResult.IsLocalUrl(url))
        {
            url = "/";
        }

        var target = request.PathBase.HasValue || mode == "logout" ? null : await auth.FormActionAsync(key, url, ct);
        context.Response.Headers.ContentSecurityPolicy =
            $"default-src 'none'; style-src 'self'; font-src 'self'; img-src 'self' https:; frame-ancestors 'none'; form-action 'self'{(target is null ? "" : " " + target)}; base-uri 'none'";
        var app = await releases.GetCurrentAsync(key, ct);
        await (app switch
        {
            AppReleaseLookupEntry => ServeAccountAsync(context, key, token, mode, url, tenant, ct),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task ServeAccountAsync(
        HttpContext context, AppKey key, string token, string mode, string url, AppTenant? tenant, CancellationToken ct)
    {
        var input = context.Request;
        if (HttpMethods.IsGet(input.Method))
        {
            await (await identity.ResolveAsync(key, token, ct) switch
            {
                AppUser { Id.Length: 0 } when mode == "logout" => ReturnAsync(context, url),
                AppUser user => RenderAccountAsync(context, key, mode, url, user.Email),
                HostingError error => ErrorAsync(context, error),
            });
            return;
        }

        if (!HttpMethods.IsPost(input.Method) || !AppUrlRules.AllowsPost(input, api: false))
        {
            await ErrorAsync(context, new HostingError(403, "origin_denied", "Use the sign-in form on this application."));
            return;
        }

        if (mode == "logout")
        {
            var loggedOut = await auth.LogoutAsync(key, token, ct);
            await (loggedOut switch
            {
                HostingSuccess => SetCookieAsync(context, SessionOptions(input), null, url),
                HostingError error => ErrorAsync(context, error),
            });
            return;
        }

        if (input.ContentLength is null or < 1 or > 4096
            || input.ContentType?.Split(';', 2)[0].Trim() != "application/x-www-form-urlencoded")
        {
            await ErrorAsync(context, HostingError.Invalid("Use the application sign-in form."));
            return;
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var body = await AppUrlRules.ReadPostAsync(input, fields, form: true, ct);
        var email = fields.GetValueOrDefault("email", "");
        var login = body switch
        {
            string => await identity.LoginAsync(key, email, fields.GetValueOrDefault("password", ""), mode == "register", tenant?.Id, ct),
            HostingError error => (AppLoginResult)error,
        };
        var language = Language(input);
        var wrong = login is HostingError { Status: 400 or 401 }
            ? WrongFields(email, fields.GetValueOrDefault("password", ""), mode == HostedAuthPage.RegisterMode, language == "pt-BR")
            : AuthFieldErrors.None;
        fields.Clear();
        await CompleteLoginAsync(context, key, tenant, url, login, mode, email, wrong, ct);
    }

    private static CookieOptions SessionOptions(HttpRequest input) => new()
    {
        HttpOnly = true,
        Secure = input.IsHttps,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = TimeSpan.FromDays(AppIdentity.LifetimeDays),
    };

    private async Task CompleteLoginAsync(HttpContext context, AppKey key, AppTenant? tenant, string url,
        AppLoginResult login, string mode, string email, AuthFieldErrors wrong, CancellationToken ct)
    {
        if (login is AppLogin { Ended.Count: > 0 } signedIn)
        {
            await auth.SessionsEndedAsync(key, signedIn.User.Id, signedIn.Ended, ct);
        }

        if (login is AppLogin candidate && tenant is not null)
        {
            if (membership is null || !await membership(key, candidate.User.Id, tenant.Id, ct))
            {
                await auth.LogoutAsync(key, candidate.Token, ct);
                await RenderAccountAsync(context, key, mode, url, email,
                    new HostingError(403, "tenant_membership_required", "This account does not belong to this tenant."));
                return;
            }
        }

        await (login switch
        {
            AppLogin success => SetCookieAsync(context, SessionOptions(context.Request), success.Token, url),
            HostingError error => RenderAccountAsync(context, key, mode, url, email, error, wrong),
        });
    }

    private async Task RenderAccountAsync(
        HttpContext context, AppKey key, string mode, string url, string email, HostingError? error = null, AuthFieldErrors? wrong = null)
    {
        var brand = branding is null ? AuthBranding.Customer : await branding(key.ProjectId, context.RequestAborted);
        var language = Language(context.Request);
        var fields = wrong ?? AuthFieldErrors.None;
        var message = fields.Any ? null : (language, error?.Status) switch
        {
            ("pt-BR", 403) => "Esta conta não pertence a este espaço.",
            (_, 403) => "This account does not belong to this tenant.",
            ("pt-BR", 401) => "Não foi possível entrar. Confira seu e-mail e sua senha.",
            ("pt-BR", 400) => "Use um e-mail válido e uma senha de 12 a 256 caracteres. Evite sequências simples.",
            ("pt-BR", not null) => "Não foi possível concluir a operação. Tente novamente.",
            (_, 401) => "Check your email and password and try again.",
            (_, 400) => "Use a valid email and a password of 12 to 256 characters. Avoid simple sequences.",
            (_, not null) => "We couldn’t complete your request. Please try again.",
            _ => null,
        };
        var suffix = language == "pt-BR" ? "&lang=pt-BR" : "";
        var page = Uri.EscapeDataString(url);
        var other = mode == HostedAuthPage.RegisterMode ? HostedAuthPage.LoginMode : HostedAuthPage.RegisterMode;
        var mount = Mount(context.Request);
        var routes = new HostedAuthRoutes(
            $"{mount}/_auth/{mode}?page={page}{suffix}", $"{mount}/_auth/{other}?page={page}{suffix}", Mounted(context.Request, url));
        await RazorResults.Page<HostedAuthPage>(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [nameof(HostedAuthPage.AppName)] = key.Name,
            [nameof(HostedAuthPage.Mode)] = mode,
            [nameof(HostedAuthPage.Email)] = email,
            [nameof(HostedAuthPage.Routes)] = routes,
            [nameof(HostedAuthPage.Error)] = message,
            [nameof(HostedAuthPage.Errors)] = fields,
            [nameof(HostedAuthPage.Language)] = language,
            [nameof(HostedAuthPage.Branding)] = brand,
            [nameof(HostedAuthPage.Methods)] = AuthMethods.Customer,
        }, error?.Status ?? StatusCodes.Status200OK).ExecuteAsync(context);
    }

    private static AuthFieldErrors WrongFields(string email, string password, bool register, bool portuguese) => new(
        Email: EmailField.Problem(email, portuguese),
        Password: PasswordField.Problem(password, register, register ? AppIdentity.MinPasswordLength : null, portuguese));

    private static Task SetCookieAsync(HttpContext context, CookieOptions options, string? token, string url)
    {
        var name = CookieName(context.Request);
        if (token is null)
        {
            context.Response.Cookies.Delete(name, options);
        }
        else
        {
            context.Response.Cookies.Append(name, token, options);
        }
        return ReturnAsync(context, url);
    }

    private static Task ReturnAsync(HttpContext context, string url)
    {
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = Mounted(context.Request, url);
        return Task.CompletedTask;
    }
}
