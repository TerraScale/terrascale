using TerraScale.Server.Features.Web.WebShared;

namespace TerraScale.Server.Features.Web.Auth;

public sealed record OAuthConsentRequest(
    string ClientId,
    string RedirectUri,
    string Scope,
    string State,
    string CodeChallenge,
    string CodeChallengeMethod,
    string ResponseType);

public static class AuthTemplates
{
    private const string DefaultNext = "/app";
    private const string DefaultScope = "openid profile email";

    public static string LoginPage(string nextUrl)
    {
        var onSubmit = WebHtml.Enc(
            "$busy = true; $error = ''; "
            + "fetch('/auth/login', {method: 'POST', credentials: 'same-origin', headers: {'Content-Type': 'application/json'}, "
            + "body: JSON.stringify({email: $email, password: $password})})"
            + $".then(r => r.ok ? window.location.assign({WebHtml.JsString(nextUrl)}) : r.json().then(d => {{ $error = d.message || 'Sign in failed.'; $busy = false; }}))"
            + ".catch(() => { $error = 'Sign in failed. Check your connection and try again.'; $busy = false; })");
        var body = $$"""
            <main class="auth-shell">
              <div class="auth-card" data-signals="{email: '', password: '', error: '', busy: false}">
                <a class="auth-brand" href="/"><img src="/assets/logo-terrascale-white.svg" alt="TerraScale" /></a>
                <h1 class="auth-title">Sign in to TerraScale</h1>
                <p class="auth-sub">Use your email and password or a linked provider.</p>
                {{SocialButtons(nextUrl)}}
                <div class="auth-divider">or</div>
                <form class="stack" data-on:submit__prevent="{{onSubmit}}">
                  <div class="alert alert-error" role="alert" data-show="$error.length > 0" data-text="$error" style="display: none"></div>
                  <label class="field">
                    <span class="field-label">Email</span>
                    <input class="input" type="email" name="email" autocomplete="email" required data-bind="email" />
                  </label>
                  <label class="field">
                    <span class="field-label">Password</span>
                    <input class="input" type="password" name="password" autocomplete="current-password" required data-bind="password" />
                  </label>
                  <button type="submit" class="btn btn-primary btn-block" data-attr:disabled="$busy" data-text="$busy ? 'Signing in…' : 'Sign in'">Sign in</button>
                </form>
                <p class="auth-footer">Need an account? <a href="{{WebHtml.Enc(WithNext("/register", nextUrl))}}">Create one</a></p>
              </div>
            </main>
            """;
        return WebHtml.RenderPage("Sign in · TerraScale", body, "auth-page");
    }

    public static string RegisterPage(string nextUrl)
    {
        var onSubmit = WebHtml.Enc(
            "$busy = true; $error = ''; "
            + "fetch('/auth/register', {method: 'POST', credentials: 'same-origin', headers: {'Content-Type': 'application/json'}, "
            + "body: JSON.stringify({name: $name, email: $email, password: $password})})"
            + $".then(r => r.ok ? window.location.assign({WebHtml.JsString(nextUrl)}) : r.json().then(d => {{ $error = d.message || 'Registration failed.'; $busy = false; }}))"
            + ".catch(() => { $error = 'Registration failed. Check your connection and try again.'; $busy = false; })");
        var body = $$"""
            <main class="auth-shell">
              <div class="auth-card" data-signals="{name: '', email: '', password: '', error: '', busy: false}">
                <a class="auth-brand" href="/"><img src="/assets/logo-terrascale-white.svg" alt="TerraScale" /></a>
                <h1 class="auth-title">Create your TerraScale account</h1>
                <p class="auth-sub">Free plan includes 3 projects and the full platform.</p>
                {{SocialButtons(nextUrl)}}
                <div class="auth-divider">or</div>
                <form class="stack" data-on:submit__prevent="{{onSubmit}}">
                  <div class="alert alert-error" role="alert" data-show="$error.length > 0" data-text="$error" style="display: none"></div>
                  <label class="field">
                    <span class="field-label">Name</span>
                    <input class="input" type="text" name="name" autocomplete="name" required data-bind="name" />
                  </label>
                  <label class="field">
                    <span class="field-label">Email</span>
                    <input class="input" type="email" name="email" autocomplete="email" required data-bind="email" />
                  </label>
                  <label class="field">
                    <span class="field-label">Password</span>
                    <input class="input" type="password" name="password" autocomplete="new-password" minlength="8" required data-bind="password" />
                    <span class="field-hint">Minimum 8 characters</span>
                  </label>
                  <button type="submit" class="btn btn-primary btn-block" data-attr:disabled="$busy" data-text="$busy ? 'Creating account…' : 'Create account'">Create account</button>
                </form>
                <p class="auth-footer">Already have an account? <a href="{{WebHtml.Enc(WithNext("/login", nextUrl))}}">Sign in</a></p>
              </div>
            </main>
            """;
        return WebHtml.RenderPage("Create account · TerraScale", body, "auth-page");
    }

    public static string ConsentPage(AuthenticatedUser user, OAuthConsentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scopes = request.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var effectiveScopes = scopes.Length == 0 ? DefaultScope.Split(' ') : scopes;
        var scopeItems = string.Concat(effectiveScopes.Select(scope =>
            $"<li class=\"consent-scope-item\"><div><strong>{WebHtml.Enc(scope)}</strong><span>{WebHtml.Enc(DescribeScope(scope))}</span></div></li>"));
        var displayName = user.Name.Length > 0 ? user.Name : user.Email;
        var body = $$"""
            <main class="auth-shell">
              <div class="auth-card">
                <a class="auth-brand" href="/"><img src="/assets/logo-terrascale-white.svg" alt="TerraScale" /></a>
                <h1 class="auth-title">Authorize {{WebHtml.Enc(request.ClientId)}}</h1>
                <p class="auth-sub">This application is requesting access to your TerraScale account.</p>
                <div class="consent-meta">
                  <span>Signed in as <strong class="text-secondary">{{WebHtml.Enc(displayName)}}</strong> · {{WebHtml.Enc(user.Email)}}</span>
                  <span>Application <span class="mono">{{WebHtml.Enc(request.ClientId)}}</span></span>
                  <span>Redirects to {{RedirectHost(request.RedirectUri)}}</span>
                </div>
                <ul class="consent-scopes">{{scopeItems}}</ul>
                <form class="stack-sm" method="post" action="/oauth/consent">
                  {{Hidden("client_id", request.ClientId)}}
                  {{Hidden("redirect_uri", request.RedirectUri)}}
                  {{Hidden("scope", string.Join(' ', effectiveScopes))}}
                  {{Hidden("state", request.State)}}
                  {{Hidden("code_challenge", request.CodeChallenge)}}
                  {{Hidden("code_challenge_method", request.CodeChallengeMethod)}}
                  {{Hidden("response_type", request.ResponseType)}}
                  <button type="submit" class="btn btn-primary btn-block" name="decision" value="approve">Authorize application</button>
                  <button type="submit" class="btn btn-ghost btn-block" name="decision" value="deny">Deny access</button>
                </form>
              </div>
            </main>
            """;
        return WebHtml.RenderPage("Authorize application · TerraScale", body, "auth-page");
    }

    public static string ConsentErrorPage(string message)
    {
        var body = $$"""
            <main class="auth-shell">
              <div class="auth-card">
                <a class="auth-brand" href="/"><img src="/assets/logo-terrascale-white.svg" alt="TerraScale" /></a>
                <h1 class="auth-title">Authorization request invalid</h1>
                <div class="alert alert-error" role="alert">{{WebHtml.Enc(message)}}</div>
                <a class="btn btn-secondary btn-block" href="/app">Back to console</a>
              </div>
            </main>
            """;
        return WebHtml.RenderPage("Authorization error · TerraScale", body, "auth-page");
    }

    private static string SocialButtons(string nextUrl) =>
        $"""
            <div class="social-grid">
                  <a class="btn btn-secondary btn-social" href="{WebHtml.Enc(WithNext("/auth/social/google/start", nextUrl))}">Continue with Google</a>
                  <a class="btn btn-secondary btn-social" href="{WebHtml.Enc(WithNext("/auth/social/github/start", nextUrl))}">Continue with GitHub</a>
                </div>
            """;

    private static string WithNext(string path, string nextUrl) =>
        nextUrl == DefaultNext ? path : $"{path}?next={WebHtml.Url(nextUrl)}";

    private static string Hidden(string name, string value) =>
        $"<input type=\"hidden\" name=\"{name}\" value=\"{WebHtml.Enc(value)}\" />";

    private static string RedirectHost(string redirectUri)
    {
        if (redirectUri.Length == 0)
        {
            return "<span class=\"text-warn\">no redirect URI provided</span>";
        }

        return Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) && uri.Authority.Length > 0
            ? $"<span class=\"mono\">{WebHtml.Enc(uri.Authority)}</span>"
            : "<span class=\"text-danger\">an invalid redirect URI</span>";
    }

    private static string DescribeScope(string scope) => scope switch
    {
        "openid" => "Confirm your TerraScale identity",
        "profile" => "Read your name",
        "email" => "Read your email address",
        "offline_access" => "Stay signed in when you are not using the app",
        _ => "Access granted for this permission",
    };
}
