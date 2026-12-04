using System.Globalization;
using TerraScale.Server.Features.Web.WebShared;

namespace TerraScale.Server.Features.Web.Dashboard.Billing;

public readonly record struct UsageTally(
    int Databases,
    int Collections,
    long Documents,
    int Buckets,
    long Objects,
    long StorageBytes,
    int ApiKeys,
    int Unavailable)
{
    public static UsageTally Empty => default;

    public static UsageTally Failed => new(0, 0, 0, 0, 0, 0, 0, 1);

    public UsageTally Add(UsageTally other) => new(
        Databases + other.Databases,
        Collections + other.Collections,
        Documents + other.Documents,
        Buckets + other.Buckets,
        Objects + other.Objects,
        StorageBytes + other.StorageBytes,
        ApiKeys + other.ApiKeys,
        Unavailable + other.Unavailable);
}

public sealed record BillingSnapshot(int Projects, UsageTally Usage, DateTimeOffset MeasuredAt);

public static class BillingTemplates
{
    public const int FreeProjectLimit = 3;
    public const long FreeStorageLimitBytes = 500L * 1024L * 1024L;
    public const long FreeDocumentLimit = 100_000L;
    public const string ViewSignals = "{\"activeTab\":\"billing\",\"billingAction\":\"\"}";

    public static bool StripeConfigured() =>
        Environment.GetEnvironmentVariable("TS_STRIPE_SECRET_KEY") is { Length: > 0 }
            || Environment.GetEnvironmentVariable("STRIPE_SECRET_KEY") is { Length: > 0 };

    public static string RenderWorkspace(BillingSnapshot snapshot, ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(config);
        var usage = snapshot.Usage;
        var signals = WebHtml.Enc("{billingAction: ''}");
        return $"""
            <main id="workspace-main" class="workspace" data-signals="{signals}">
            <header class="workspace-header">
            <div class="stack-sm"><h1 class="workspace-title">Billing &amp; Usage</h1><span class="muted">Live usage across all of your projects. Measured {WebHtml.Enc(WebHtml.FormatDate(snapshot.MeasuredAt))}.</span></div>
            <button type="button" class="btn btn-secondary btn-sm" data-on:click="@get('/app/_/billing')">Refresh usage</button>
            </header>
            <div class="workspace-body stack-lg">
            {RenderUnavailableNotice(usage)}
            {RenderPlanCard(config)}
            {RenderStats(snapshot)}
            {RenderQuotas(snapshot)}
            {RenderPlans()}
            </div>
            </main>
            """;
    }

    private static string RenderUnavailableNotice(UsageTally usage) =>
        usage.Unavailable == 0
            ? string.Empty
            : $"<div class=\"alert alert-warn\"><span>{AppShellTemplate.Count(usage.Unavailable)} usage source(s) could not be read. Totals below may be incomplete.</span></div>";

    private static string RenderPlanCard(ServerConfig config)
    {
        var stripeConfigured = StripeConfigured();
        var billingStatus = stripeConfigured
            ? "<span class=\"badge badge-ok\">Stripe connected</span>"
            : "<span class=\"badge badge-warn\">Stripe not configured on this node</span>";
        return $"""
            <section class="card stack">
            <div class="card-header">
            <div class="stack-sm">
            <span class="stat-label">Current plan</span>
            <div class="row"><h2 class="card-title">Free</h2><span class="badge badge-accent">Active</span></div>
            <p class="card-sub">$0 / month · {AppShellTemplate.Count(FreeProjectLimit)} projects · {WebHtml.Enc(WebHtml.FormatBytes(FreeStorageLimitBytes))} storage · 100k documents</p>
            </div>
            <div class="row">
            <button type="button" class="btn btn-secondary" data-on:click="{BillingAction("portal")}">Manage Billing Portal</button>
            </div>
            </div>
            <div class="row">
            <span class="badge badge-muted mono">Region {WebHtml.Enc(config.Region)}</span>
            <span class="badge badge-muted mono">Node {WebHtml.Enc(config.Node)}</span>
            {billingStatus}
            </div>
            </section>
            """;
    }

    private static string RenderStats(BillingSnapshot snapshot)
    {
        var usage = snapshot.Usage;
        return $"""
            <section class="grid-4">
            {StatCard("Projects", AppShellTemplate.Count(snapshot.Projects), $"{AppShellTemplate.Count(usage.Databases)} databases · {AppShellTemplate.Count(usage.Collections)} collections")}
            {StatCard("Documents", AppShellTemplate.Count(usage.Documents), $"Across {AppShellTemplate.Count(usage.Collections)} collections")}
            {StatCard("Storage", WebHtml.FormatBytes(usage.StorageBytes), $"{AppShellTemplate.Count(usage.Objects)} objects in {AppShellTemplate.Count(usage.Buckets)} buckets")}
            {StatCard("API Keys", AppShellTemplate.Count(usage.ApiKeys), "Active keys across all projects")}
            </section>
            """;
    }

    private static string RenderQuotas(BillingSnapshot snapshot)
    {
        var usage = snapshot.Usage;
        return $"""
            <section class="card stack">
            <div class="card-header"><div><h2 class="card-title">Free plan quotas</h2><p class="card-sub">Upgrade any time to raise these limits. Every feature is available on every tier.</p></div></div>
            {QuotaRow("Projects", snapshot.Projects, FreeProjectLimit, $"{AppShellTemplate.Count(snapshot.Projects)} of {AppShellTemplate.Count(FreeProjectLimit)}")}
            {QuotaRow("Storage", usage.StorageBytes, FreeStorageLimitBytes, $"{WebHtml.FormatBytes(usage.StorageBytes)} of {WebHtml.FormatBytes(FreeStorageLimitBytes)}")}
            {QuotaRow("Documents", usage.Documents, FreeDocumentLimit, $"{AppShellTemplate.Count(usage.Documents)} of {AppShellTemplate.Count(FreeDocumentLimit)}")}
            <div class="row-between"><span class="field-label">API keys &amp; buckets</span><span class="muted">{AppShellTemplate.Count(usage.ApiKeys)} keys · {AppShellTemplate.Count(usage.Buckets)} buckets · included on every plan</span></div>
            </section>
            """;
    }

    private static string RenderPlans() => $"""
        <section class="stack">
        <div><h2 class="card-title">Plans</h2><p class="card-sub">Checkout and subscription management are handled securely by Stripe.</p></div>
        <div class="pricing-grid">
        <article class="pricing-card">
        <div class="row-between"><h3>Free</h3><span class="badge badge-ok">Current</span></div>
        <div class="pricing-price">$0 <small>/ mo</small></div>
        <ul class="pricing-list"><li>3 projects</li><li>500 MB storage</li><li>100k documents</li><li>Full Hybrid DB, Auth, Files &amp; API keys</li></ul>
        <button type="button" class="btn btn-secondary btn-block" aria-disabled="true">Current plan</button>
        </article>
        <article class="pricing-card featured">
        <div class="row-between"><h3>Pro</h3><span class="badge badge-accent">Popular</span></div>
        <div class="pricing-price">$29 <small>/ mo</small></div>
        <ul class="pricing-list"><li>25 projects</li><li>25 GB storage</li><li>5M documents</li><li>OAuth clients</li><li>Priority multi-region routing</li></ul>
        <button type="button" class="btn btn-primary btn-block" data-on:click="{BillingAction("checkout_pro")}">Upgrade to Pro</button>
        </article>
        <article class="pricing-card">
        <h3>Scale</h3>
        <div class="pricing-price">$149 <small>/ mo</small></div>
        <ul class="pricing-list"><li>Unlimited projects</li><li>250 GB storage</li><li>50M documents</li><li>Dedicated nodes &amp; SLA</li></ul>
        <button type="button" class="btn btn-secondary btn-block" data-on:click="{BillingAction("checkout_scale")}">Upgrade to Scale</button>
        </article>
        </div>
        </section>
        """;

    private static string StatCard(string label, string value, string sub) => $"""
        <div class="stat-card"><span class="stat-label">{WebHtml.Enc(label)}</span><span class="stat-value">{WebHtml.Enc(value)}</span><span class="stat-sub">{WebHtml.Enc(sub)}</span></div>
        """;

    private static string QuotaRow(string label, long used, long limit, string detail)
    {
        var percent = limit <= 0 ? 0d : Math.Min(100d, used * 100d / limit);
        var tone = percent switch
        {
            >= 90d => "danger",
            >= 70d => "warn",
            _ => "ok",
        };
        var width = percent.ToString("0.##", CultureInfo.InvariantCulture);
        return $"""
            <div class="stack-sm">
            <div class="row-between"><span class="field-label">{WebHtml.Enc(label)}</span><span class="muted">{WebHtml.Enc(detail)}</span></div>
            <div class="progress" role="progressbar" aria-label="{WebHtml.Enc(label)}" aria-valuemin="0" aria-valuemax="100" aria-valuenow="{width}"><div class="progress-bar {tone}" style="width: {width}%"></div></div>
            </div>
            """;
    }

    private static string BillingAction(string action) =>
        WebHtml.Enc($"$billingAction = {WebHtml.JsString(action)}; @post('/app/_/billing/action')");
}
