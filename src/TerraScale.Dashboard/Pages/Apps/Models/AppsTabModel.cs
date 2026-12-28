using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppsTabModel(
    string ProjectId,
    IReadOnlyList<HostedAppInfo> Apps,
    bool CanManage,
    DashboardError? Error = null,
    IReadOnlyList<string>? Databases = null)
{
    public const string Tab = "apps";
    public const string Rollback = "rollback";
    public const string Deploy = "deploy";
    public const string Delete = "delete";
    public const int MaxAppsPerProject = 10;
    public const string CreateDrawerId = "create-app-drawer";
    public const string NamePattern = @"[a-z](?:[a-z0-9\-]{0,30}[a-z0-9])?";
    public const string NameRule = "Use 1–32 lowercase letters, digits or hyphens. Begin with a letter and end with a letter or digit.";
    public const string DefaultBundleMeta = "No file chosen";

    public static readonly string WasmChangeExpr =
        "const input = evt.target; if (!input || !input.matches('input[type=\"file\"][data-wasm-bundle]')) return; "
        + "evt.stopPropagation(); "
        + "const root = input.closest('[data-wasm-upload]'); if (!root) return; "
        + "const seq = Number(root.dataset.wasmSeq || 0) + 1; root.dataset.wasmSeq = String(seq); "
        + "const meta = root.querySelector('[data-drop-meta]'); "
        + "if (meta) { meta.removeAttribute('role'); meta.textContent = meta.dataset.defaultMeta || 'No file chosen'; } "
        + "const panel = root.querySelector('[data-wasm-panel]'); "
        + "const nameEl = root.querySelector('[data-wasm-name]'); "
        + "const sizeEl = root.querySelector('[data-wasm-size]'); "
        + "const barEl = root.querySelector('[data-wasm-bar]'); "
        + "const fillEl = root.querySelector('[data-wasm-fill]'); "
        + "const errEl = root.querySelector('[data-wasm-error]'); "
        + "const hintEl = root.querySelector('[data-wasm-hint]'); "
        + "const setState = (state, msg) => { "
        + "if (panel) panel.style.display = state === 'idle' ? 'none' : ''; "
        + "root.querySelectorAll('[data-wasm-pill]').forEach(p => { p.style.display = p.dataset.wasmPill === state ? '' : 'none'; }); "
        + "if (fillEl) fillEl.style.background = state === 'error' ? 'var(--ts-fill-danger)' : state === 'warn' ? 'var(--ts-fill-warn)' : 'var(--ts-fill-ok)'; "
        + "if (errEl) { errEl.style.display = state === 'error' ? '' : 'none'; errEl.textContent = state === 'error' ? msg : ''; } "
        + "if (hintEl) { hintEl.style.display = state !== 'error' && state !== 'idle' ? '' : 'none'; hintEl.textContent = state !== 'error' && state !== 'idle' ? msg : ''; } "
        + "}; "
        + "const f = input.files && input.files[0]; "
        + "if (!f) { input.setCustomValidity(''); if (nameEl) nameEl.textContent = ''; if (sizeEl) sizeEl.textContent = ''; if (barEl) barEl.setAttribute('aria-valuenow', '0'); if (fillEl) fillEl.style.width = '0%'; setState('idle', ''); return; } "
        + string.Create(CultureInfo.InvariantCulture, $"const max = {DeployAppRequest.MaxComponentBytes}; ")
        + "const fmt = n => n < 1024 ? n + ' B' : n < 1048576 ? (n / 1024).toFixed(1) + ' KiB' : (n / 1048576).toFixed(2) + ' MiB'; "
        + "const pct = Math.min(100, Math.round((f.size / max) * 100)); "
        + "if (nameEl) nameEl.textContent = f.name; "
        + "if (sizeEl) sizeEl.textContent = fmt(f.size) + ' / 4 MiB'; "
        + "if (barEl) barEl.setAttribute('aria-valuenow', String(pct)); "
        + "if (fillEl) fillEl.style.width = pct + '%'; "
        + "const fail = m => { setState('error', m); input.setCustomValidity(m); }; "
        + "if (f.size < 8 || f.size > max) { fail(f.size > max ? 'Bundle exceeds the 4 MiB uncompressed limit.' : 'File is too small to be a Wasm app bundle. Run ts build and choose the generated .wasm file.'); return; } "
        + "setState('checking', 'Checking Wasm bundle header...'); input.setCustomValidity('Checking Wasm bundle header...'); "
        + "f.slice(0, 8).arrayBuffer().then(buf => { "
        + "if (String(seq) !== root.dataset.wasmSeq || !input.files || input.files[0] !== f) return; "
        + "const b = new Uint8Array(buf); "
        + "const magic = b.length === 8 && b[0] === 0 && b[1] === 97 && b[2] === 115 && b[3] === 109; "
        + "if (!magic) { fail('Not a Wasm file. Run ts build and choose the generated .wasm file.'); return; } "
        + "if (!(b[4] === 13 && b[5] === 0 && b[6] === 1 && b[7] === 0)) { fail(b[4] === 1 && b[5] === 0 && b[6] === 0 && b[7] === 0 ? 'This is a plain Wasm module, not an app bundle. Run ts build and choose the generated .wasm file.' : 'Unsupported Wasm version. Run ts build and choose the generated .wasm file.'); return; } "
        + "if (f.size === 8) { fail('This file has a Wasm header but no code. Run ts build and choose the generated .wasm file.'); return; } "
        + "input.setCustomValidity(''); "
        + "if (f.size > 2097152) { setState('warn', 'App bundle header recognized. Large file: the gzipped bundle must stay under 1 MiB. The full bundle is checked when you deploy.'); } "
        + "else { setState('valid', 'App bundle header recognized. The full bundle is compiled and checked when you deploy.'); } "
        + "}).catch(() => { if (String(seq) === root.dataset.wasmSeq && input.files && input.files[0] === f) fail('Could not read this file. Choose it again.'); });";

    public static readonly string WasmResetExpr =
        "const roots = evt.target?.querySelectorAll ? evt.target.querySelectorAll('[data-wasm-upload]') : []; "
        + "roots.forEach(root => { "
        + "root.dataset.wasmSeq = String(Number(root.dataset.wasmSeq || 0) + 1); "
        + "const fi = root.querySelector('input[type=\"file\"][data-wasm-bundle]'); if (fi) fi.setCustomValidity(''); "
        + "const m = root.querySelector('[data-drop-meta]'); if (m) { m.removeAttribute('role'); m.textContent = m.dataset.defaultMeta || 'No file chosen'; } "
        + "const panel = root.querySelector('[data-wasm-panel]'); if (panel) panel.style.display = 'none'; "
        + "root.querySelectorAll('[data-wasm-pill]').forEach(p => { p.style.display = 'none'; }); "
        + "const nameEl = root.querySelector('[data-wasm-name]'); if (nameEl) nameEl.textContent = ''; "
        + "const sizeEl = root.querySelector('[data-wasm-size]'); if (sizeEl) sizeEl.textContent = ''; "
        + "const barEl = root.querySelector('[data-wasm-bar]'); if (barEl) barEl.setAttribute('aria-valuenow', '0'); "
        + "const fillEl = root.querySelector('[data-wasm-fill]'); if (fillEl) fillEl.style.width = '0%'; "
        + "const errEl = root.querySelector('[data-wasm-error]'); if (errEl) { errEl.style.display = 'none'; errEl.textContent = ''; } "
        + "const hintEl = root.querySelector('[data-wasm-hint]'); if (hintEl) { hintEl.style.display = 'none'; hintEl.textContent = ''; } "
        + "});";

    public string PageUrl => DashboardTabs.PageUrl(Tab, ProjectId);

    public string RefreshUrl => DashboardTabs.FragmentUrl(Tab, ProjectId);

    public string RollbackUrl => DashboardTabs.ActionUrl(Tab, Rollback, ProjectId);

    public string DeployUrl => DashboardTabs.ActionUrl(Tab, Deploy, ProjectId);

    public string DeleteUrl => DashboardTabs.ActionUrl(Tab, Delete, ProjectId);

    public IReadOnlyList<string> DatabaseNames => Databases ?? [];

    public bool MoreDatabases { get; init; }

    public int TotalReleases => Apps.Sum(static app => app.Releases.Count);

    public int ActiveDeployments => Apps.Count(static app => app.Version.Length > 0);

    public DateTimeOffset? LatestUpdatedAt => Apps.Count > 0 ? Apps.Max(static app => app.UpdatedAt) : null;

    public string DeleteSubmitExpression => ConsoleActions.Submit(DeleteUrl);

    public static string LocalDevQuickstart =>
        "ts new my-app\ncd my-app\nts dev";

    public string CliQuickstart =>
        $"ts new my-app\ncd my-app\nts deploy --project {ProjectId}";

    public static string UploadId(string? app) => app is null ? "create-app" : "deploy-app-" + app;

    public static string DeleteDialogId(string app) => "delete-app-" + app;

    public static string DeployPanelId(string app) => "deploy-panel-" + app;

    public static string SignalKey(string? app) => app is null ? "create" : "release_" + app.Replace('-', '_');

    public static string ShortVersion(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version[..Math.Min(version.Length, 12)];
    }

    public static AppRelease? ActiveRelease(HostedAppInfo app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Releases.FirstOrDefault(release => string.Equals(release.Version, app.Version, StringComparison.Ordinal));
    }

    public static string DisplayHost(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            return address;
        }

        var authority = uri.IsDefaultPort ? uri.Host : string.Create(CultureInfo.InvariantCulture, $"{uri.Host}:{uri.Port}");
        var path = uri.AbsolutePath.TrimEnd('/');
        return path.Length > 0 ? $"{authority}{path}" : authority;
    }

    public string ConfirmRollback(HostedAppInfo app, AppRelease release)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(release);
        var binding = release.Database is { } database
            ? $"This release has {(database.ReadOnly ? "read-only" : "read and write")} access to {database.Name}."
            : "This release has no project database access.";
        return ConsoleActions.ConfirmSubmit(
            RollbackUrl,
            $"Version {ShortVersion(release.Version)} replaces version {ShortVersion(app.Version)} right away. {binding} The app keeps its data, and you can switch back from the release list.",
            "Roll back this app?",
            "Roll back",
            danger: false,
            target: app.Name,
            targetKind: "App",
            busyLabel: "Rolling back…");
    }
}
