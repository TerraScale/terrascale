using TerraScale.Hosting;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.ContainerDeployments;
using TerraScale.Server.Features.Hosting;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Projects.Transfers;

public readonly union TransferBlockersOutcome(IReadOnlyList<TransferBlocker>, SystemStorageError);

public readonly union TransferFitOutcome(TransferFitReport, SystemStorageError);

public sealed class TransferFit
{
    private readonly BillingStore billing;
    private readonly SystemStore systemStore;
    private readonly PlatformProductAccess products;
    private readonly TimeProvider time;
    private readonly AppService? apps;
    private readonly AppMerchantDirectory? merchants;
    private readonly ContainerAllowlist? containers;
    private readonly AppDomainStore? domains;
    private readonly AppAuthClients? signIn;
    private readonly ContainerRegistry? registry;
    private readonly long? testStorageLimit;

    internal TransferFit(
        BillingStore billing,
        SystemStore systemStore,
        PlatformProductAccess products,
        TimeProvider time,
        AppService? apps,
        AppMerchantDirectory? merchants,
        ContainerAllowlist? containers,
        AppDomainStore? domains = null,
        AppAuthClients? signIn = null,
        ContainerRegistry? registry = null,
        long? testStorageLimit = null)
    {
        this.testStorageLimit = testStorageLimit;
        this.domains = domains;
        this.signIn = signIn;
        this.registry = registry;
        this.billing = billing;
        this.systemStore = systemStore;
        this.products = products;
        this.time = time;
        this.apps = apps;
        this.merchants = merchants;
        this.containers = containers;
    }

    public const string PastDueCode = "transfer_past_due";
    public const string PlatformCode = "transfer_platform_project";
    public const string PaymentsBoundCode = "transfer_payments_bound";
    public const string ContainersBoundCode = "transfer_containers_bound";
    public const string LimitCode = "transfer_plan_limit";
    public const string ProductCode = "transfer_product_unavailable";
    public const string UsageCode = "transfer_usage_limit";

    private const string LocalMerchant = "local";

    private readonly record struct Account(PlanInfo Plan, bool PastDue);

    private readonly union AccountOutcome(Account, SystemStorageError);

    public async ValueTask<TransferBlockersOutcome> SenderBlockersAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        var blockers = new List<TransferBlocker>();
        if (project.IsPlatform || PlatformIdentity.IsPlatformProject(project.Id))
        {
            blockers.Add(new TransferBlocker(PlatformCode, "The platform project cannot be transferred."));
            return blockers;
        }

        switch (await AccountAsync(project.OwnerId, cancellationToken))
        {
            case Account { PastDue: true }:
                blockers.Add(new TransferBlocker(PastDueCode, "Your account has an unpaid invoice. Pay the open invoice in Billing, or contact support, then start the transfer again."));
                break;
            case Account:
                break;
            case SystemStorageError s:
                return s;
        }

        switch (await BoundBlockersAsync(project.Id, cancellationToken))
        {
            case IReadOnlyList<TransferBlocker> bound:
                blockers.AddRange(bound);
                break;
            case SystemStorageError s:
                return s;
        }

        return blockers;
    }

    public async ValueTask<TransferFitOutcome> EvaluateAsync(ProjectInfo project, string receiverId, ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        var senderBlockers = await SenderBlockersAsync(project, cancellationToken);
        if (senderBlockers is SystemStorageError senderError)
        {
            return senderError;
        }

        var blockers = new List<TransferBlocker>();
        if (senderBlockers is not IReadOnlyList<TransferBlocker> senderList)
        {
            return new SystemStorageError("The transfer check gave no result.");
        }

        foreach (var blocker in senderList)
        {
            blockers.Add(blocker.Code == PastDueCode
                ? blocker with { Message = "The sending account has an unpaid invoice. The sender must pay it in Billing, or contact support, before this transfer can finish." }
                : blocker);
        }

        var receiverOutcome = await AccountAsync(receiverId, cancellationToken);
        if (receiverOutcome is SystemStorageError receiverError)
        {
            return receiverError;
        }

        if (receiverOutcome is not Account receiver)
        {
            return new SystemStorageError("The transfer check gave no result.");
        }

        if (receiver.PastDue)
        {
            blockers.Add(new TransferBlocker(PastDueCode, "Your account has an unpaid invoice. Pay the open invoice in Billing, or contact support, then accept again."));
        }

        var usage = await billing.GetProjectUsageAsync(project.Id, project.OwnerId, cancellationToken);
        var accountUsage = await billing.GetAccountUsageAsync(receiverId, cancellationToken);
        var projectQuota = await billing.CheckProjectQuotaAsync(receiverId, cancellationToken);
        var overrideOutcome = await billing.GetProjectPlanOverrideAsync(project.Id, cancellationToken);
        var databases = await systemStore.ListDatabasesAsync(project.Id, cancellationToken);
        var pools = await systemStore.ListUserPoolDatabasesAsync(project.Id, cancellationToken);
        if (pools is SystemStorageError poolsError)
        {
            return poolsError;
        }

        if (usage is BillingStorageError usageError)
        {
            return new SystemStorageError(usageError.Message);
        }

        if (accountUsage is BillingStorageError accountError)
        {
            return new SystemStorageError(accountError.Message);
        }

        if (databases is SystemStorageError databasesError)
        {
            return databasesError;
        }

        if (usage is not ProjectUsageResponse projectUsage)
        {
            return new SystemStorageError("The transfer check gave no result.");
        }

        if (accountUsage is not AccountUsageResponse receiverUsage)
        {
            return new SystemStorageError("The transfer check gave no result.");
        }

        var maxRegions = databases switch
        {
            IReadOnlyList<DatabaseInfo> list => list.Count == 0 ? 0 : list.Max(static db => Math.Max(1, db.Regions.Count)),
            SystemStorageError => 0,
        };
        if (pools is ItemPage<DatabaseInfo> { Items: { Count: > 0 } poolDatabases })
        {
            maxRegions = Math.Max(maxRegions, poolDatabases.Max(static db => db.Regions.Count));
        }

        var planOverride = overrideOutcome switch
        {
            ProjectPlanOverrideInfo info => info,
            BillingNotFound => null,
            BillingStorageError => null,
        };
        if (overrideOutcome is BillingStorageError overrideError)
        {
            return new SystemStorageError(overrideError.Message);
        }

        var keepsOverride = planOverride is not null && transfer.KeepPlanOverride;
        var projectLimits = keepsOverride && planOverride is { } kept ? kept.Limits : receiver.Plan.Limits;
        var rows = new List<TransferLimitRow>();
        switch (projectQuota)
        {
            case QuotaAvailable { Limit: long.MaxValue } available:
                rows.Add(new TransferLimitRow(BillingStore.ProjectsResource, "Projects", available.Used, available.Used + 1, null));
                break;
            case QuotaAvailable available:
                rows.Add(new TransferLimitRow(BillingStore.ProjectsResource, "Projects", available.Used, available.Used + 1, available.Limit));
                break;
            case PlanLimitExceeded exceeded:
                rows.Add(new TransferLimitRow(BillingStore.ProjectsResource, "Projects", exceeded.Used, exceeded.Used + 1, exceeded.Limit));
                blockers.Add(new TransferBlocker(
                    LimitCode,
                    $"Your {receiver.Plan.Name} plan allows {exceeded.Limit} projects and you have {exceeded.Used}. Upgrade your plan or delete a project, then accept again.",
                    BillingStore.ProjectsResource,
                    exceeded.Limit,
                    exceeded.Used,
                    exceeded.Used + 1));
                break;
            case BillingStorageError s:
                return new SystemStorageError(s.Message);
        }

        AddPerProject(rows, blockers, receiver.Plan.Name, BillingStore.DatabasesResource, "Databases in this project", projectUsage.DatabasesCount, projectLimits.MaxDatabasesPerProject);
        AddPerProject(rows, blockers, receiver.Plan.Name, BillingStore.BucketsResource, "Buckets in this project", projectUsage.BucketsCount, projectLimits.MaxBucketsPerProject);
        if ((projectLimits.MaxRegionsPerDatabase ?? PlanLimits.RegionsFor(keepsOverride && planOverride is { } o ? o.PlanSlug : receiver.Plan.Slug)) is { } regionLimit)
        {
            rows.Add(new TransferLimitRow("regions_per_database", "Regions per database", maxRegions, maxRegions, regionLimit));
            if (maxRegions > regionLimit)
            {
                blockers.Add(new TransferBlocker(
                    LimitCode,
                    $"A database in this project runs in {maxRegions} regions and your {receiver.Plan.Name} plan allows {regionLimit}. Upgrade your plan, or ask the sender to remove regions first.",
                    "regions_per_database",
                    regionLimit,
                    maxRegions,
                    maxRegions));
            }
        }

        var capped = receiver.Plan.PerMillionRequestsCents is null;
        var warnings = new List<TransferWarning>();
        var storageAfter = receiverUsage.StorageBytes + projectUsage.StorageBytes;
        var storageLimit = !capped && testStorageLimit is { } testLimit ? testLimit : receiver.Plan.Limits.MaxStorageBytes;
        rows.Add(new TransferLimitRow(BillingStore.StorageResource, "Storage on your account", receiverUsage.StorageBytes, storageAfter, storageLimit < 0 ? null : storageLimit));
        if (storageLimit >= 0 && storageAfter > storageLimit)
        {
            if (capped)
            {
                blockers.Add(new TransferBlocker(
                    LimitCode,
                    $"This project stores {FormatBytes(projectUsage.StorageBytes)}. With it your account would use {FormatBytes(storageAfter)} of the {FormatBytes(storageLimit)} on your {receiver.Plan.Name} plan. Upgrade your plan or free up storage, then accept again.",
                    BillingStore.StorageResource,
                    storageLimit,
                    receiverUsage.StorageBytes,
                    storageAfter));
            }
            else
            {
                warnings.Add(new TransferWarning("storage_overage", $"Your account would use {FormatBytes(storageAfter)} of the {FormatBytes(storageLimit)} included in your plan. Extra storage is billed."));
            }
        }

        var now = time.GetUtcNow();
        var elapsedDays = Math.Max(1.0, (now - new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero)).TotalDays);
        var daysInMonth = DateTime.DaysInMonth(now.Year, now.Month);
        var remainingDays = Math.Max(0.0, daysInMonth - elapsedDays);
        var dailyRate = projectUsage.MonthlyRequests / elapsedDays;
        var last30 = (long)Math.Round(dailyRate * 30);
        var expectedRest = (long)Math.Round(dailyRate * remainingDays);
        var requestLimit = receiver.Plan.Limits.MaxMonthlyRequests;
        var requestsAfter = receiverUsage.MonthlyRequests + expectedRest;
        rows.Add(new TransferLimitRow("monthly_requests", "Operations this month", receiverUsage.MonthlyRequests, requestsAfter, requestLimit < 0 ? null : requestLimit));
        if (requestLimit >= 0 && requestsAfter > requestLimit)
        {
            if (capped)
            {
                blockers.Add(new TransferBlocker(
                    UsageCode,
                    $"This project makes about {last30:N0} operations in 30 days. With it your account would reach about {requestsAfter:N0} of the {requestLimit:N0} operations on your {receiver.Plan.Name} plan this month. Upgrade your plan, then accept again.",
                    "monthly_requests",
                    requestLimit,
                    receiverUsage.MonthlyRequests,
                    requestsAfter));
            }
            else
            {
                warnings.Add(new TransferWarning("usage_overage", $"With this project your account would make about {requestsAfter:N0} operations this month, above the {requestLimit:N0} included. Extra operations are billed."));
            }
        }

        switch (await ProductBlockersAsync(project.Id, receiverId, cancellationToken))
        {
            case IReadOnlyList<TransferBlocker> product:
                blockers.AddRange(product);
                break;
            case SystemStorageError s:
                return s;
        }

        if (planOverride is { } ending && !keepsOverride)
        {
            warnings.Add(new TransferWarning("plan_override_ends", $"This project has its own {ending.PlanName} plan from TerraScale. It ends with the transfer and the project follows your {receiver.Plan.Name} plan."));
        }

        if (transfer.Personal)
        {
            warnings.Add(new TransferWarning("personal_project", "This is the sender's Personal Project. It becomes a team project in your account, and the sender gets a new empty Personal Project."));
        }

        if (receiver.Plan.Slug == "enterprise")
        {
            warnings.Add(new TransferWarning("invoice_review", "Your Enterprise invoice includes this project from the switch on. Your account team reviews the next invoice."));
        }

        return new TransferFitReport(
            blockers.Count == 0,
            receiver.Plan.Slug,
            receiver.Plan.Name,
            receiver.Plan.MonthlyPriceCents,
            receiver.Plan.Currency,
            rows,
            blockers,
            warnings,
            last30,
            expectedRest,
            planOverride is not null && !keepsOverride,
            planOverride?.PlanSlug);
    }

    private static void AddPerProject(List<TransferLimitRow> rows, List<TransferBlocker> blockers, string planName, string resource, string label, long used, long limit)
    {
        rows.Add(new TransferLimitRow(resource, label, used, used, limit < 0 ? null : limit));
        if (limit >= 0 && used > limit)
        {
            blockers.Add(new TransferBlocker(
                LimitCode,
                $"This project has {used} {label.Split(' ')[0].ToLowerInvariant()} and your {planName} plan allows {limit} per project. Upgrade your plan, or ask the sender to remove some first.",
                resource,
                limit,
                used,
                used));
        }
    }

    public static readonly IReadOnlyList<string> CostCodes = ["storage_overage", "usage_overage"];

    public static string Costs(TransferFitReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return string.Join(',', report.Warnings.Select(static warning => warning.Code).Where(static code => CostCodes.Contains(code, StringComparer.Ordinal)).Order(StringComparer.Ordinal).DefaultIfEmpty("none"));
    }

    public static TransferWarning? NewCost(TransferFitReport report, ProjectTransfer transfer)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(transfer);
        if (transfer.AcceptedCosts is null)
        {
            return null;
        }

        var seen = transfer.AcceptedCosts.Split(',', StringSplitOptions.RemoveEmptyEntries);
        return report.Warnings.FirstOrDefault(warning => CostCodes.Contains(warning.Code, StringComparer.Ordinal) && !seen.Contains(warning.Code, StringComparer.Ordinal));
    }

    internal async ValueTask<InvoiceMarkOutcome> SenderInvoiceMarkAsync(string projectId, string senderId, CancellationToken cancellationToken)
    {
        switch (await AccountAsync(senderId, cancellationToken))
        {
            case Account { Plan.Slug: "enterprise" }:
                break;
            case Account:
                return new NoInvoiceMark();
            case SystemStorageError s:
                return s;
        }

        return await billing.GetProjectUsageAsync(projectId, senderId, cancellationToken) switch
        {
            ProjectUsageResponse usage => new InvoiceMark(usage.MonthlyRequests, usage.StorageBytes),
            BillingStorageError s => new SystemStorageError(s.Message),
        };
    }

    private async ValueTask<AccountOutcome> AccountAsync(string userId, CancellationToken cancellationToken) =>
        await billing.ReadAccountBillingAsync(userId, cancellationToken) switch
        {
            AccountBilling account => new Account(account.Effective, string.Equals(account.Subscription.Status, "past_due", StringComparison.Ordinal)),
            BillingNotFound nf => new SystemStorageError(nf.Message),
            BillingStorageError s => new SystemStorageError(s.Message),
        };

    private async ValueTask<TransferBlockersOutcome> BoundBlockersAsync(string projectId, CancellationToken cancellationToken)
    {
        var blockers = new List<TransferBlocker>();
        if (containers is not null)
        {
            switch (containers.Current())
            {
                case AllowedContainers allowed when allowed.For(projectId).Count > 0:
                    blockers.Add(new TransferBlocker(ContainersBoundCode, "This project runs container services set up by TerraScale. Contact support to move it."));
                    break;
                case AllowedContainers:
                    break;
                case ContainerError error:
                    return new SystemStorageError(error.Message);
            }
        }

        switch (await HostedAppNamesAsync(projectId, cancellationToken))
        {
            case IReadOnlyList<string> names when merchants is not null:
                foreach (var name in names)
                {
                    if (merchants.For(new AppKey(projectId, name)).Any(static merchant => !string.Equals(merchant.Id, LocalMerchant, StringComparison.Ordinal)))
                    {
                        blockers.Add(new TransferBlocker(PaymentsBoundCode, $"The app '{name}' takes payments into an account connected by TerraScale. Contact support to move this project."));
                        break;
                    }
                }

                break;
            case IReadOnlyList<string>:
                break;
            case SystemStorageError s:
                return s;
        }

        return blockers;
    }

    private async ValueTask<TransferBlockersOutcome> ProductBlockersAsync(string projectId, string receiverId, CancellationToken cancellationToken)
    {
        var blockers = new List<TransferBlocker>();
        switch (await HostedAppNamesAsync(projectId, cancellationToken))
        {
            case IReadOnlyList<string> { Count: > 0 } names:
                switch (await products.CheckAsync(receiverId, PlatformFeatures.Apps, cancellationToken))
                {
                    case PlatformFeatureEnabled:
                        break;
                    case PlatformFeatureDisabled:
                        blockers.Add(new TransferBlocker(ProductCode, $"This project has {names.Count} hosted apps and Apps is not turned on for your account. Ask support to turn it on, or ask the sender to remove the apps."));
                        break;
                    case SystemStorageError s:
                        return s;
                }

                break;
            case IReadOnlyList<string>:
                break;
            case SystemStorageError s:
                return s;
        }

        switch (ContainerUse(projectId))
        {
            case ProjectContainerUse use:
                var gates = new (bool Used, string Feature, string Message)[]
                {
                    (use.Containers, PlatformFeatures.Containers, "This project runs container services and Containers is not turned on for your account. Ask support to turn it on."),
                    (use.Registry, PlatformFeatures.Registry, "This project keeps container images in the TerraScale registry and Registry is not turned on for your account. Ask support to turn it on."),
                };
                foreach (var gate in gates.Where(static gate => gate.Used))
                {
                    switch (await GateBlockerAsync(receiverId, gate.Feature, gate.Message, cancellationToken))
                    {
                        case TransferBlocker blocker:
                            blockers.Add(blocker);
                            break;
                        case GateOpen:
                            break;
                        case SystemStorageError s:
                            return s;
                    }
                }

                break;
            case SystemStorageError s:
                return s;
        }

        return blockers;
    }

    private async ValueTask<GateBlockerOutcome> GateBlockerAsync(string receiverId, string feature, string message, CancellationToken cancellationToken) =>
        await products.CheckAsync(receiverId, feature, cancellationToken) switch
        {
            PlatformFeatureEnabled => new GateOpen(),
            PlatformFeatureDisabled => new TransferBlocker(ProductCode, message),
            SystemStorageError s => s,
        };

    internal ContainerUseOutcome ContainerUse(string projectId)
    {
        if (containers is null)
        {
            return new ProjectContainerUse(false, false);
        }

        return containers.Current() switch
        {
            AllowedContainers allowed => new ProjectContainerUse(
                allowed.For(projectId).Count > 0,
                registry is not null && allowed.For(projectId).Any(registry.Hosts)),
            ContainerError error => new SystemStorageError(error.Message),
        };
    }

    internal async ValueTask<int?> SignInClientCountAsync(string projectId, IReadOnlyList<string> appNames, CancellationToken cancellationToken)
    {
        if (signIn is null)
        {
            return 0;
        }

        var total = 0;
        foreach (var name in appNames)
        {
            switch (await signIn.ListAsync(new AppKey(projectId, name), cancellationToken))
            {
                case AppAuthClientList list:
                    total += list.Items.Count;
                    break;
                case HostingError:
                    return null;
            }
        }

        return total;
    }

    internal async ValueTask<IReadOnlyList<InheritedItemSource>?> SignInClientItemsAsync(string projectId, CancellationToken cancellationToken)
    {
        if (signIn is null)
        {
            return [];
        }

        if (await HostedAppNamesAsync(projectId, cancellationToken) is not IReadOnlyList<string> names)
        {
            return null;
        }

        var items = new List<InheritedItemSource>();
        foreach (var name in names)
        {
            switch (await signIn.ListAsync(new AppKey(projectId, name), cancellationToken))
            {
                case AppAuthClientList list:
                    items.AddRange(list.Items.Select(client => new InheritedItemSource(
                        $"{name}/{client.Id}",
                        $"{name}: {client.Name}",
                        client.BackchannelLogoutUri is { Length: > 0 } logout
                            ? $"{string.Join(", ", client.RedirectUris)} · logout {logout}"
                            : string.Join(", ", client.RedirectUris),
                        client.CreatedAt)));
                    break;
                case HostingError:
                    return null;
            }
        }

        return items;
    }

    internal async ValueTask<IReadOnlyList<InheritedItemSource>?> CustomDomainItemsAsync(string projectId, CancellationToken cancellationToken) =>
        domains is null
            ? []
            : await domains.ListProjectAsync(projectId, cancellationToken, includeClaims: false) switch
            {
                AppDomainSet set => [.. set.Records.Select(static record => new InheritedItemSource(record.Id, record.Host + record.Path, $"app {record.App}", record.CreatedAt))],
                AppDomainError => null,
            };

    internal async ValueTask<int?> CustomDomainCountAsync(string projectId, CancellationToken cancellationToken) =>
        domains is null
            ? 0
            : await domains.ListProjectAsync(projectId, cancellationToken, includeClaims: false) switch
            {
                AppDomainSet set => set.Records.Count,
                AppDomainError => null,
            };

    internal async ValueTask<HostedAppNamesOutcome> HostedAppNamesAsync(string projectId, CancellationToken cancellationToken)
    {
        if (apps is null)
        {
            return Array.Empty<string>();
        }

        return await apps.ListAsync(projectId, cancellationToken) switch
        {
            HostedAppList list => list.Items.Select(static app => app.Name).ToArray(),
            HostingError error => new SystemStorageError(error.Message),
        };
    }

    internal static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} MiB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0.#} KiB",
        < 1L << 10 => $"{bytes} B",
    };
}

public readonly union HostedAppNamesOutcome(IReadOnlyList<string>, SystemStorageError);

public readonly record struct ProjectContainerUse(bool Containers, bool Registry);

public readonly record struct InvoiceMark(long MonthlyRequests, long StorageBytes);

public readonly record struct NoInvoiceMark;

public readonly union InvoiceMarkOutcome(InvoiceMark, NoInvoiceMark, SystemStorageError);

public sealed record InheritedItemSource(string Id, string Name, string Detail, DateTimeOffset CreatedAt);

public readonly union ContainerUseOutcome(ProjectContainerUse, SystemStorageError);

public readonly record struct GateOpen;

public readonly union GateBlockerOutcome(TransferBlocker, GateOpen, SystemStorageError);
