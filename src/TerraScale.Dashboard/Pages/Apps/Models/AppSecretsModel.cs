using System.Text.RegularExpressions;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public sealed record AppSecretActor(string Display, string Tooltip);

public sealed partial record AppSecretsViewModelData(
    string ProjectId,
    string AppName,
    string PageUrl,
    DateTimeOffset Now,
    bool CanManage,
    IReadOnlyList<AppSecretMetadata> Secrets,
    IReadOnlyDictionary<string, AppSecretActor>? Actors = null,
    DashboardError? Error = null,
    bool IsLoading = false)
{
    public const string SectionId = "app-secrets-section";
    public const string FragmentAction = "secrets-fragment";
    public const string SaveAction = "secrets-save";
    public const string DeleteAction = "secrets-delete";
    public const string AddDialogId = "apps-secret-add-dialog";
    public const string AddFormId = "apps-secret-add-form";
    public const string KindText = "text";
    public const string KindPkcs12 = "pkcs12";
    public const string KindPem = "pem";
    public const string NamePattern = "[A-Z_][A-Z0-9_]{0,63}";
    public const string NameRule = "Use 1–64 uppercase letters, digits or underscores. Begin with a letter or underscore.";
    public const int MaxSecretsPerApp = 200;
    public const int MaxPlainBytes = 65536;
    public const int MaxPasswordBytes = 1024;
    public const int ExpiryWarningDays = 30;

    public string RefreshUrl =>
        AppOperationsFormat.AppendQuery(
            DashboardTabs.ActionUrl(AppsRoutes.Tab, FragmentAction, ProjectId),
            AppsRoutes.AppQuery,
            AppName);

    public string SaveUrl => SectionActionUrl(SaveAction);

    public string DeleteUrl => SectionActionUrl(DeleteAction);

    private string SectionActionUrl(string action)
    {
        var url = AppOperationsFormat.AppendQuery(DashboardTabs.ActionUrl(AppsRoutes.Tab, action, ProjectId), AppsRoutes.AppQuery, AppName);
        return AppOperationsFormat.AppendQuery(url, AppsRoutes.SectionQuery, AppsRoutes.SectionKey(AppSection.Secrets));
    }

    public int ExpiredCount => Secrets.Count(s => ExpiryState(s.CertificateNotAfter, Now) == "expired");

    public int ExpiringOnlyCount => Secrets.Count(s => ExpiryState(s.CertificateNotAfter, Now) == "expiring");

    public int ExpiringSoonCount => ExpiredCount + ExpiringOnlyCount;

    public string CertificateAlertTitle => ExpiredCount > 0 ? "Certificate expired" : "Certificate renewal needed";

    public string CertificateAlertMessage
    {
        get
        {
            var expired = ExpiredCount;
            var expiring = ExpiringOnlyCount;
            if (expired > 0 && expiring > 0)
            {
                var expPart = expired == 1 ? "1 certificate has expired" : $"{expired} certificates have expired";
                var soonPart = expiring == 1 ? "1 expires within 30 days" : $"{expiring} expire within 30 days";
                return $"{expPart} and {soonPart}. Replace them to avoid outages.";
            }

            if (expired > 0)
            {
                return expired == 1
                    ? "1 certificate has expired. Replace it to avoid outages."
                    : $"{expired} certificates have expired. Replace them to avoid outages.";
            }

            return expiring == 1
                ? "1 certificate expires within 30 days. Replace it to avoid outages."
                : $"{expiring} certificates expire within 30 days. Replace them to avoid outages.";
        }
    }

    public AppSecretActor ResolveActor(string? updatedBy)
    {
        if (updatedBy is not { Length: > 0 } raw)
        {
            return new AppSecretActor("Unknown", "Unknown actor");
        }

        if (Actors is not null && Actors.TryGetValue(raw, out var resolved))
        {
            return resolved;
        }

        if (raw.StartsWith("user:", StringComparison.Ordinal))
        {
            return new AppSecretActor("Former member", $"Former member ({raw[5..]})");
        }

        if (raw.StartsWith("key:", StringComparison.Ordinal))
        {
            return new AppSecretActor("Revoked API key", $"Revoked API key ({raw[4..]})");
        }

        return new AppSecretActor(raw, raw);
    }

    public static bool IsValidName(string? name) =>
        name is { Length: >= 1 and <= 64 } && SecretNameRegex().IsMatch(name);

    public static string ReplaceDialogId(string secretName) => $"apps-secret-replace-{secretName}";

    public static string ReplaceFormId(string secretName) => $"apps-secret-replace-form-{secretName}";

    public static string DeleteDialogId(string secretName) => $"apps-secret-delete-{secretName}";

    public static string KindLabel(string kind) => kind switch
    {
        KindText => "Text",
        KindPkcs12 => "Certificate (.p12)",
        KindPem => "PEM",
        _ => kind,
    };

    public static string ExpiryState(DateTimeOffset? notAfter, DateTimeOffset now)
    {
        if (notAfter is not { } expiry)
        {
            return "none";
        }

        if (expiry <= now)
        {
            return "expired";
        }

        return expiry - now <= TimeSpan.FromDays(ExpiryWarningDays) ? "expiring" : "ok";
    }

    public static (string Label, string Tone) ExpiryBadge(DateTimeOffset? notAfter, DateTimeOffset now) =>
        ExpiryState(notAfter, now) switch
        {
            "expired" => ("Expired", DashboardTones.Danger),
            "expiring" => ("Expires soon", DashboardTones.Warn),
            "ok" => ("Valid", DashboardTones.Ok),
            _ => ("No expiry", DashboardTones.Muted),
        };

    public static string DeleteWarning(string appName, string secretName, string kind)
    {
        var impact = kind switch
        {
            KindPkcs12 => "Outgoing TLS connections and signing that use this certificate fail immediately.",
            KindPem => "Requests, TLS verification or signing that use this certificate or key fail immediately.",
            _ => "Requests, integrations and background jobs reading this secret fail immediately.",
        };
        return $"Deleting {secretName} from {appName} removes it permanently and clears cached copies right away. {impact} This cannot be undone.";
    }

    [GeneratedRegex("^[A-Z_][A-Z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SecretNameRegex();
}
