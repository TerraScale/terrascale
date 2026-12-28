using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Containers.Models;

public enum ContainersAccess
{
    Owner,
    OwnerOnly,
    Disabled,
}

public sealed record ContainersTabModel(
    string ProjectId,
    ContainersAccess Access,
    IReadOnlyList<ContainerServiceView> Services,
    DashboardError? Error = null)
{
    public const string Tab = "containers";
    public const string Deploy = "deploy";
    public const string Rollback = "rollback";
    public const int MaxReleasesPerDay = 20;
    public const string DigestPrefix = "@sha256:";

    public ContainerUsageView? Usage { get; init; }

    public DashboardError? UsageError { get; init; }

    public bool UsageCollected { get; init; } = true;

    public string PageUrl => DashboardTabs.PageUrl(Tab, ProjectId);

    public string RefreshUrl => DashboardTabs.FragmentUrl(Tab, ProjectId);

    public string DeployUrl => DashboardTabs.ActionUrl(Tab, Deploy, ProjectId);

    public string RollbackUrl => DashboardTabs.ActionUrl(Tab, Rollback, ProjectId);


    public int ActiveServices => Services.Count(static service => service.Active is not null);

    public int AwaitingOperator => Services.Count(static service => service.InProgress);

    public int FailedServices => Services.Count(static service => service.Rollout == ContainerRolloutStates.Failed);

    public static string DeployFormId(string service) => "container-deploy-" + service;

    public static string DeployPanelId(string service) => "container-deploy-panel-" + service;

    public static string ToggleSignal(string service) =>
        "_containerDeployOpen_" + string.Concat(service.Select(static c => char.IsAsciiLetterOrDigit(c) ? c : '_'));

    public static string ImagePattern(string repository) =>
        string.Concat(repository.Select(static c => "\\^$.|?*+()[]{}/".Contains(c, StringComparison.Ordinal) ? $"\\{c}" : c.ToString())) + "@sha256:[0-9a-f]{64}";

    public static string Digest(string image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var at = image.LastIndexOf('@');
        return at < 0 ? image : image[(at + 1)..];
    }

    public static string ShortDigest(string image)
    {
        var digest = Digest(image);
        const string prefix = "sha256:";
        return digest.StartsWith(prefix, StringComparison.Ordinal) && digest.Length > prefix.Length + 12
            ? digest[..(prefix.Length + 12)]
            : digest;
    }

    public const int RegistryPreviewTags = 5;

    public static string PushHint(string service) => $"ts registry push {service} <oci-layout-directory> --tag TAG";

    public static (string Label, string Tone) TagStatus(ContainerServiceView service, ContainerRegistryTagView tag)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(tag);
        if (service.Active is { } active && Digest(active.Image) == tag.Digest)
        {
            return ("Active", DashboardTones.Ok);
        }

        return service.Digests is { } approved && approved.Contains(tag.Digest, StringComparer.Ordinal)
            ? ("Approved", DashboardTones.Info)
            : ("Uploaded", DashboardTones.Muted);
    }

    public static string VersionLabel(long version) => string.Create(CultureInfo.InvariantCulture, $"v{version}");

    public static (string Label, string Tone) RolloutStatus(string rollout) => rollout switch
    {
        ContainerRolloutStates.Active => ("Active", DashboardTones.Ok),
        ContainerRolloutStates.Pending => ("Waiting for operator", DashboardTones.Info),
        ContainerRolloutStates.Applying => ("Applying", DashboardTones.Info),
        ContainerRolloutStates.Failed => ("Failed", DashboardTones.Danger),
        ContainerRolloutStates.Superseded => ("Superseded", DashboardTones.Muted),
        _ => ("No release yet", DashboardTones.Muted),
    };

    public static (string Label, string Tone) ServiceStatus(ContainerServiceView service)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (service.ManagedInRegion is { } region)
        {
            return ($"Managed in {region.ToUpperInvariant()}", DashboardTones.Muted);
        }

        return RolloutStatus(service.Rollout);
    }

    public static string KindLabel(ContainerReleaseView release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return release.Kind == "rollback" && release.RollbackOf is { } target
            ? $"Rollback to {VersionLabel(target)}"
            : release.Kind == "rollback" ? "Rollback" : "Deploy";
    }

    public static string CpuTime(long nanos)
    {
        var seconds = nanos / 1_000_000_000d;
        return seconds < 3_600
            ? string.Create(CultureInfo.InvariantCulture, $"{seconds:0.##} CPU-s")
            : string.Create(CultureInfo.InvariantCulture, $"{seconds / 3_600:0.###} core-h");
    }

    public static string MemoryTime(long byteSeconds)
    {
        var gibHours = byteSeconds / (1_073_741_824d * 3_600);
        return gibHours >= 0.01
            ? string.Create(CultureInfo.InvariantCulture, $"{gibHours:0.###} GiB-h")
            : string.Create(CultureInfo.InvariantCulture, $"{byteSeconds / (1_048_576d * 3_600):0.###} MiB-h");
    }

    public static string Duration(long milliseconds)
    {
        var span = TimeSpan.FromMilliseconds(milliseconds);
        return span.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{span.TotalHours:0.#} h")
            : span.TotalMinutes >= 1
                ? string.Create(CultureInfo.InvariantCulture, $"{span.TotalMinutes:0.#} min")
                : string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds:0.#} s");
    }

    public static string Money(string amount, string currency) =>
        decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? string.Create(CultureInfo.InvariantCulture, $"{value:0.00##} {currency}")
            : $"{amount} {currency}";

    public static (string Color, string Label) HourCell(ContainerUsageHourView hour)
    {
        ArgumentNullException.ThrowIfNull(hour);
        return hour.State switch
        {
            ContainerUsageHourStates.Final => ("var(--ts-fill-ok)", "final"),
            ContainerUsageHourStates.Provisional => ("var(--ts-fill-info)", "provisional"),
            _ => ("var(--ts-fill-warn)", "missing"),
        };
    }

    public static IReadOnlyList<string> CoverageWarnings(ContainerUsageView usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        var coverage = usage.Coverage;
        var warnings = new List<string>();
        if (coverage.MissingHours > 0)
        {
            warnings.Add(Plural(coverage.MissingHours, "hour has", "hours have") + " no usage export yet. Those hours count as zero.");
        }

        if (coverage.HasGaps)
        {
            warnings.Add($"Sampling gaps total {Duration(usage.Totals.GapMs)}. Memory is unmeasured across gaps longer than 30 seconds.");
        }

        if (coverage.HasUnmeteredNetwork)
        {
            warnings.Add($"Network traffic was unmetered for {Duration(usage.Totals.NetUnmeteredMs)}.");
        }

        if (coverage.HasUnattributedUsage)
        {
            warnings.Add("Some usage could not be attributed to a service and is excluded.");
        }

        if (coverage.HasAttributionConflicts)
        {
            warnings.Add("Some containers were claimed by more than one project. That usage is disputed and excluded.");
        }

        if (coverage.RejectedSourceFiles > 0)
        {
            warnings.Add(Plural(coverage.RejectedSourceFiles, "usage export was", "usage exports were") + " rejected and not counted.");
        }

        if (usage.Totals.Resets > 0)
        {
            warnings.Add(Plural((int)Math.Min(usage.Totals.Resets, int.MaxValue), "counter reset was", "counter resets were") + " detected in this window. Compare totals with care.");
        }

        return warnings;
    }

    public string ConfirmDeploy(ContainerServiceView service)
    {
        ArgumentNullException.ThrowIfNull(service);
        var current = service.Active is { } active
            ? $"{VersionLabel(active.Version)} stays the active release until an operator applies the change."
            : "It becomes active once an operator applies it.";
        var message = $"This records {VersionLabel(service.Version + 1)} for {service.Service}. {current} Each service allows {MaxReleasesPerDay} requests a day.";
        return ConsoleActions.ConfirmSubmitDynamic(
            DeployUrl,
            DashboardJson.JsString(message),
            "Request a release?",
            "Request release",
            danger: false,
            targetExpression: "el.elements.namedItem('image').value",
            targetKind: "Image",
            busyLabel: "Requesting release…");
    }

    public string ConfirmRollback(ContainerServiceView service, ContainerReleaseView release)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(release);
        var active = service.Active is { } current ? VersionLabel(current.Version) : "The active release";
        return ConsoleActions.ConfirmSubmit(
            RollbackUrl,
            $"This records {VersionLabel(service.Version + 1)} with the image of {VersionLabel(release.Version)} ({ShortDigest(release.Image)}). {active} stays the active release until an operator applies the change.",
            $"Request a rollback to {VersionLabel(release.Version)}?",
            "Request rollback",
            danger: false,
            target: service.Service,
            targetKind: "Service",
            busyLabel: "Requesting rollback…");
    }

    private static string Plural(int count, string one, string many) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? one : many)}");
}
