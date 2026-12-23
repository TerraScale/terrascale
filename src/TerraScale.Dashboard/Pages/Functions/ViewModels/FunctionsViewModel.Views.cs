using System.Text.Json;
using TerraScale.Dashboard.Pages.Functions.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Functions.ViewModels;

internal static partial class FunctionsViewModel
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static ValueTask<FunctionsViewData> LoadViewAsync(
        TerraScaleClient client, string projectId, FunctionDetail detail, FunctionsView page, string environment, WorkspaceView view, CancellationToken cancellationToken) => page switch
    {
        FunctionsView.Overview => OverviewAsync(client, projectId, detail.Name, environment, cancellationToken),
        FunctionsView.Code => CodeAsync(client, projectId, detail, environment, cancellationToken),
        FunctionsView.Test => TestViewAsync(client, projectId, detail, environment, view, cancellationToken),
        FunctionsView.Invocations => InvocationsAsync(client, projectId, detail.Name, environment, view, cancellationToken),
        FunctionsView.Metrics => MetricsAsync(client, projectId, detail.Name, environment, view, cancellationToken),
        FunctionsView.Versions => VersionsAsync(client, projectId, detail.Name, view, cancellationToken),
        FunctionsView.Settings => SettingsAsync(client, projectId, cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(page)),
    };

    private static async ValueTask<FunctionsViewData> OverviewAsync(TerraScaleClient client, string projectId, string name, string environment, CancellationToken cancellationToken)
    {
        var issues = client.Functions.ListIssuesAsync(projectId, name, null, 5, cancellationToken);
        var failures = client.Functions.ListInvocationsAsync(projectId, name, new FunctionInvocationFilter(Status: FunctionInvocationStatus.Failed), environment, null, 5, cancellationToken);
        var metrics = client.Functions.GetMetricsAsync(projectId, name, FunctionMetricsRange.Day, environment, null, null, cancellationToken);
        await Task.WhenAll(issues, failures, metrics);
        return new OverviewData(ItemsOf(await issues), ItemsOf(await failures), await metrics switch
        {
            FunctionMetrics found => found.Totals,
            ApiFailure => null,
        });
    }

    private static async ValueTask<FunctionsViewData> CodeAsync(TerraScaleClient client, string projectId, FunctionDetail detail, string environment, CancellationToken cancellationToken)
    {
        if (await VersionToShowAsync(client, projectId, detail, environment, cancellationToken) is not { } shown)
        {
            return new CodeData(null, null, null);
        }

        var versionTask = client.Functions.GetVersionAsync(projectId, detail.Name, shown, cancellationToken);
        var sourcesTask = client.Functions.GetSourcesAsync(projectId, detail.Name, shown, cancellationToken);
        await Task.WhenAll(versionTask, sourcesTask);
        var version = await versionTask switch
        {
            FunctionVersionDetail found => Summary(found),
            ApiFailure => null,
        };
        return await sourcesTask switch
        {
            FunctionSources sources => new CodeData(version, sources, null),
            ApiFailure failure => new CodeData(version, null, DashboardErrorMapper.Map(failure)),
        };
    }

    private static async ValueTask<string?> VersionToShowAsync(TerraScaleClient client, string projectId, FunctionDetail detail, string environment, CancellationToken cancellationToken)
    {
        if (detail.Environments.FirstOrDefault(state => string.Equals(state.Environment, environment, StringComparison.Ordinal))?.Active is { } active)
        {
            return active.Id;
        }

        return ItemsOf(await client.Functions.ListVersionsAsync(projectId, detail.Name, null, 1, cancellationToken)) is [{ } latest, ..] ? latest.Id : null;
    }

    private static async ValueTask<FunctionsViewData> TestViewAsync(
        TerraScaleClient client, string projectId, FunctionDetail detail, string environment, WorkspaceView view, CancellationToken cancellationToken)
    {
        var asked = view[FunctionsRoutes.VersionQuery];
        var shown = asked.Length > 0 ? asked : await VersionToShowAsync(client, projectId, detail, environment, cancellationToken);
        if (shown is null)
        {
            return new TestData(null, [], string.Empty, "{}");
        }

        var versionTask = client.Functions.GetVersionAsync(projectId, detail.Name, shown, cancellationToken);
        var selected = view[FunctionsRoutes.InvocationQuery];
        var invocationTask = selected.Length > 0 ? client.Functions.GetInvocationAsync(projectId, detail.Name, selected, cancellationToken) : null;
        await Task.WhenAll(new Task?[] { versionTask, invocationTask }.OfType<Task>());
        var sample = invocationTask is null ? null : await invocationTask switch
        {
            FunctionInvocationDetail invocation => invocation,
            ApiFailure => null,
        };
        return await versionTask switch
        {
            FunctionVersionDetail version => new TestData(Summary(version), HandlersOf(version.Manifest), sample?.Handler ?? view["handler"], sample is null ? "{}" : Indent(sample.Event)),
            ApiFailure failure => new ViewFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    private static List<string> HandlersOf(JsonElement manifest) =>
        manifest.ValueKind == JsonValueKind.Object && manifest.TryGetProperty("handlers", out var handlers) && handlers.ValueKind == JsonValueKind.Array
            ? [.. handlers.EnumerateArray().Select(static handler => handler.TryGetProperty("name", out var name) ? name.GetString() : null).OfType<string>()]
            : [];

    internal static string Indent(JsonElement value) => JsonSerializer.Serialize(value, Indented);

    private static async ValueTask<FunctionsViewData> InvocationsAsync(
        TerraScaleClient client, string projectId, string name, string environment, WorkspaceView view, CancellationToken cancellationToken)
    {
        var filter = new FunctionInvocationFilter(
            Status: FunctionsQuery.Status(view["status"]),
            Trigger: FunctionsQuery.Trigger(view["trigger"]),
            Handler: view["handler"] is { Length: > 0 } handler ? handler : null);
        var listTask = client.Functions.ListInvocationsAsync(projectId, name, filter, environment, view["cursor"] is { Length: > 0 } cursor ? cursor : null, PageSize, cancellationToken);
        var selected = view[FunctionsRoutes.InvocationQuery];
        var detailTask = selected.Length > 0 ? client.Functions.GetInvocationAsync(projectId, name, selected, cancellationToken) : null;
        await Task.WhenAll(new Task?[] { listTask, detailTask }.OfType<Task>());
        var page = await listTask switch
        {
            ItemPage<FunctionInvocationSummary> found => found,
            ApiFailure => new ItemPage<FunctionInvocationSummary>([], null),
        };
        var (items, next) = (page.Items, page.NextCursor);
        if (detailTask is null)
        {
            return new InvocationsData(items, next, filter, null, null);
        }

        return await detailTask switch
        {
            FunctionInvocationDetail detail => new InvocationsData(items, next, filter, detail, null),
            ApiFailure failure => new InvocationsData(items, next, filter, null, DashboardErrorMapper.Map(failure)),
        };
    }

    private static async ValueTask<FunctionsViewData> MetricsAsync(
        TerraScaleClient client, string projectId, string name, string environment, WorkspaceView view, CancellationToken cancellationToken)
    {
        var range = FunctionsQuery.Range(view[FunctionsRoutes.RangeQuery]);
        return await client.Functions.GetMetricsAsync(projectId, name, range, environment, null, null, cancellationToken) switch
        {
            FunctionMetrics metrics => new MetricsData(range, metrics),
            ApiFailure failure => new ViewFailed(DashboardErrorMapper.Map(failure)),
        };
    }

    private static async ValueTask<FunctionsViewData> VersionsAsync(TerraScaleClient client, string projectId, string name, WorkspaceView view, CancellationToken cancellationToken)
    {
        var listTask = client.Functions.ListVersionsAsync(projectId, name, view["cursor"] is { Length: > 0 } cursor ? cursor : null, PageSize, cancellationToken);
        var selected = view[FunctionsRoutes.VersionQuery];
        var detailTask = selected.Length > 0 ? client.Functions.GetVersionAsync(projectId, name, selected, cancellationToken) : null;
        await Task.WhenAll(new Task?[] { listTask, detailTask }.OfType<Task>());
        var page = await listTask switch
        {
            ItemPage<FunctionVersionSummary> found => found,
            ApiFailure => new ItemPage<FunctionVersionSummary>([], null),
        };
        var detail = detailTask is null ? null : await detailTask switch
        {
            FunctionVersionDetail found => found,
            ApiFailure => null,
        };
        return new VersionsData(page.Items, page.NextCursor, detail);
    }

    private static async ValueTask<FunctionsViewData> SettingsAsync(TerraScaleClient client, string projectId, CancellationToken cancellationToken) =>
        await client.Projects.ListDatabasesAsync(projectId, cancellationToken) switch
        {
            IReadOnlyList<DatabaseInfo> databases => new SettingsData([.. databases.Where(static database => database.Tenant is null).Select(static database => database.Name)], null),
            ApiFailure failure => new SettingsData([], DashboardErrorMapper.Map(failure)),
        };

    private static IReadOnlyList<T> ItemsOf<T>(ListPageOutcome<T> outcome) => outcome switch
    {
        ItemPage<T> page => page.Items,
        ApiFailure => [],
    };

    private static FunctionVersionSummary Summary(FunctionVersionDetail detail) => new(
        detail.Id, detail.Number, detail.State, detail.CreatedAt, detail.CreatedBy, detail.Language, detail.SizeBytes, detail.Origin,
        detail.HasSources, detail.ActiveIn, detail.CandidateIn, detail.Message, detail.SchemaMismatch);
}
