using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Billing;

public sealed class BillingActionEndpoint(RequestAuth auth) : EndpointWithoutRequest<IResult>
{
    private const string NotConfiguredMessage =
        "Stripe billing is not configured on this node yet. Set TS_STRIPE_SECRET_KEY to enable checkout and the billing portal.";

    private const string UnavailableMessage =
        "Stripe billing is not available on this node yet. Please try again later.";

    private const string ResetSignals = "{\"billingAction\":\"\"}";

    public override void Configure()
    {
        Post("/app/_/billing/action");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser => await ReadSignalsAsync(cancellationToken),
            UnauthorizedCaller => AppShellTemplate.RedirectStream(AppShellTemplate.LoginRedirect),
        };
    }

    private async ValueTask<IResult> ReadSignalsAsync(CancellationToken cancellationToken)
    {
        var signals = await WebSignals.ReadDocumentAsync(HttpContext, cancellationToken);
        return signals switch
        {
            JsonDocument document => Dispatch(ReadBillingAction(document)),
            InvalidSignalPayload invalid => AppShellTemplate.ToastStream("error", invalid.Message),
            null => AppShellTemplate.ToastStream("error", "Missing signals payload."),
        };
    }

    private static IResult Dispatch(string action) => action switch
    {
        "checkout_pro" => Launch("/billing/checkout", "{\"plan\":\"pro\"}", "Opening Stripe Checkout for the Pro plan…"),
        "checkout_scale" => Launch("/billing/checkout", "{\"plan\":\"scale\"}", "Opening Stripe Checkout for the Scale plan…"),
        "portal" => Launch("/billing/portal", "{}", "Opening the Stripe billing portal…"),
        _ => AppShellTemplate.ToastStream("error", "Unknown billing action."),
    };

    private static IResult Launch(string url, string bodyJson, string pendingMessage)
    {
        if (!BillingTemplates.StripeConfigured())
        {
            return DatastarSse.Stream(async (sse, cancellationToken) =>
            {
                await DatastarSse.PatchSignalsAsync(sse, ResetSignals, cancellationToken: cancellationToken);
                await DatastarSse.PatchToastAsync(sse, "info", NotConfiguredMessage, cancellationToken);
            });
        }

        var script = BuildRedirectScript(url, bodyJson);
        return DatastarSse.Stream(async (sse, cancellationToken) =>
        {
            await DatastarSse.PatchSignalsAsync(sse, ResetSignals, cancellationToken: cancellationToken);
            await DatastarSse.PatchToastAsync(sse, "info", pendingMessage, cancellationToken);
            await DatastarSse.PatchElementsAsync(sse, script, selector: "body", mode: "append", cancellationToken: cancellationToken);
        });
    }

    private static string BuildRedirectScript(string url, string bodyJson) =>
        "<script data-effect=\"el.remove()\">(() => {"
            + "const show = (kind, text) => {"
            + "const region = document.getElementById('toast-region');"
            + "if (!region) { return; }"
            + "const toast = document.createElement('div');"
            + "toast.className = 'toast toast-' + kind;"
            + "const label = document.createElement('span');"
            + "label.textContent = text;"
            + "const dismiss = document.createElement('button');"
            + "dismiss.type = 'button';"
            + "dismiss.className = 'btn btn-ghost btn-sm';"
            + "dismiss.textContent = 'Dismiss';"
            + "dismiss.addEventListener('click', () => toast.remove());"
            + "toast.append(label, dismiss);"
            + "region.replaceChildren(toast);"
            + "};"
            + $"const fallback = {WebHtml.JsString(UnavailableMessage)};"
            + "const fail = () => show('error', fallback);"
            + "const safe = (target) => typeof target === 'string'"
            + " && (target.startsWith('https://') || (target.startsWith('/') && !target.startsWith('//')));"
            + $"fetch({WebHtml.JsString(url)}, {{"
            + "method: 'POST',"
            + "credentials: 'same-origin',"
            + "headers: { 'Content-Type': 'application/json', 'Accept': 'application/json' },"
            + $"body: {WebHtml.JsString(bodyJson)}"
            + "}).then((r) => r.json().then((data) => {"
            + "if (r.ok && data && safe(data.url)) { window.location.assign(data.url); return; }"
            + "show('error', (data && typeof data.message === 'string' && data.message) || fallback);"
            + "}, fail), fail);"
            + "})();</script>";

    private static string ReadBillingAction(JsonDocument document)
    {
        using var signals = document;
        return WebSignals.GetString(signals.RootElement, "billingAction");
    }
}
