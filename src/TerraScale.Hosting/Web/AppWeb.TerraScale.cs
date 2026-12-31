using Microsoft.AspNetCore.Http;
using TerraScale.Ui.Components;
using TerraScale.Ui.Runtime;

namespace TerraScale.Hosting;

public sealed record TerraScaleSubject(string Subject, string Page);
public readonly record struct TerraScaleRedirect;
public readonly union TerraScaleSignInResult(TerraScaleSubject, TerraScaleRedirect, HostingError);
public delegate ValueTask<TerraScaleSignInResult> TerraScaleSignIn(HttpContext context, AppKey key, CancellationToken ct);

public sealed partial class AppWeb
{
    private async Task TerraScaleAsync(HttpContext context, AppKey key, AppKey app, AppTenant? tenant, CancellationToken ct)
    {
        if (platformSignIn is null || !HttpMethods.IsGet(context.Request.Method)
            || await releases.GetCurrentAsync(app, ct) is not AppReleaseLookupEntry)
        {
            await ErrorAsync(context, HostingError.Missing());
            return;
        }

        var result = await platformSignIn(context, app, ct);
        switch (result)
        {
            case TerraScaleRedirect:
                return;
            case HostingError error:
                await ErrorAsync(context, error);
                return;
            case TerraScaleSubject subject:
                var login = await identity.LoginTerraScaleAsync(key, subject.Subject, tenant?.Id, ct);
                await CompleteLoginAsync(context, key, tenant, subject.Page, login, HostedAuthPage.LoginMode, "", AuthFieldErrors.None, ct);
                return;
        }
    }
}
