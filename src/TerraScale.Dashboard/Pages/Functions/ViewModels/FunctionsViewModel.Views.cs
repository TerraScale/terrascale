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
        var (openIssues, issuesMissing) = PartOf(await issues);
        var (lastFailures, failuresMissing) = PartOf(await failures);
        var day = await metrics switch
        {
            FunctionMetrics found => found,
            ApiFailure => null,
        };
        return new OverviewData(openIssues, lastFailures, day?.Totals, [.. issuesMissing.Union(failuresMissing).Union(day?.MissingRegions ?? []).Order(StringComparer.Ordinal)]);
    }

    private static async ValueTask<FunctionsViewData> CodeAsync(TerraScaleClient client, string projectId, FunctionDetail detail, string environment, CancellationToken cancellationToken)
    {
        var selection = await VersionToShowAsync(client, projectId, detail, environment, cancellationToken);
        if (selection.Error is { } error)
        {
            return error;
        }

        if (selection.Id is not { } shown)
        {
            return new CodeData(null, null, null);
        }

        var versionTask = client.Functions.GetVersionAsync(projectId, detail.Name, shown, cancellationToken);
        var sourcesTask = client.Functions.GetSourcesAsync(projectId, detail.Name, shown, cancellationToken);
        await Task.WhenAll(versionTask, sourcesTask);
        return await versionTask switch
        {
            ApiFailure failure => new ViewFailed(DashboardErrorMapper.Map(failure)),
            FunctionVersionDetail version => await sourcesTask switch
            {
                FunctionSources sources => new CodeData(Summary(version), sources, null),
                ApiFailure failure => new CodeData(Summary(version), null, DashboardErrorMapper.Map(failure)),
            },
        };
    }

    private static async ValueTask<(string? Id, ViewFailed? Error)> VersionToShowAsync(TerraScaleClient client, string projectId, FunctionDetail detail, string environment, CancellationToken cancellationToken)
    {
        if (detail.Environments.FirstOrDefault(state => string.Equals(state.Environment, environment, StringComparison.Ordinal))?.Active is { } active)
        {
            return (active.Id, null);
        }

        return await client.Functions.ListVersionsAsync(projectId, detail.Name, null, 1, cancellationToken) switch
        {
            ItemPage<FunctionVersionSummary> page => (page.Items.Count > 0 ? page.Items[0].Id : null, null),
            ApiFailure failure => (null, new ViewFailed(DashboardErrorMapper.Map(failure))),
        };
    }

    private static async ValueTask<FunctionsViewData> TestViewAsync(
        TerraScaleClient client, string projectId, FunctionDetail detail, string environment, WorkspaceView view, CancellationToken cancellationToken)
    {
        var asked = view[FunctionsRoutes.VersionQuery];
        (string? shown, ViewFailed? error) = asked.Length > 0 ? (asked, null) : await VersionToShowAsync(client, projectId, detail, environment, cancellationToken);
        if (error is not null)
        {
            return error;
        }

        if (shown is null)
        {
            return new TestData(null, [], string.Empty, "{}");
        }

        var versionTask = client.Functions.GetVersionAsync(projectId, detail.Name, shown, cancellationToken);
        var selected = view[FunctionsRoutes.InvocationQuery];
        var invocationTask = selected.Length > 0 ? client.Functions.GetInvocationAsync(projectId, detail.Name, selected, cancellationToken) : null;
        await Task.WhenAll(new Task?[] { versionTask, invocationTask }.OfType<Task>());
        return await versionTask switch
        {
            ApiFailure failure => new ViewFailed(DashboardErrorMapper.Map(failure)),
            FunctionVersionDetail version => invocationTask is null
                ? new TestData(Summary(version), HandlersOf(version.Manifest), view["handler"], "{}")
                : await invocationTask switch
                {
                    FunctionInvocationDetail sample => new TestData(Summary(version), HandlersOf(version.Manifest), sample.Handler, Indent(sample.Event)),
                    ApiFailure failure => new ViewFailed(DashboardErrorMapper.Map(failure)),
                },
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
        return await listTask switch
        {
            ApiFailure failure => new ViewFailed(DashboardErrorMapper.Map(failure)),
            ItemPage<FunctionInvocationSummary> page => detailTask is null
                ? new InvocationsData(page.Items, page.NextCursor, filter, null, null, view["cursor"], page.MissingRegions)
                : await detailTask switch
                {
                    FunctionInvocationDetail detail => new InvocationsData(page.Items, page.NextCursor, filter, detail, null, view["cursor"], page.MissingRegions),
                    ApiFailure failure => new InvocationsData(page.Items, page.NextCursor, filter, null, UnreadInvocation(failure), view["cursor"], page.MissingRegions),
                },
        };
    }

    private static DashboardError UnreadInvocation(ApiFailure failure) =>
        DashboardErrorMapper.Map(failure) is { Code: not "region_unavailable" } error
            ? error
            : new DashboardError(
                "This invocation can’t be shown right now",
                "It may have run in a region that did not answer. Try again in a moment.",
                StatusCodes.Status503ServiceUnavailable,
                DashboardTones.Warn,
                "region_unavailable");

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
        return await listTask switch
        {
            ApiFailure failure => new ViewFailed(DashboardErrorMapper.Map(failure)),
            ItemPage<FunctionVersionSummary> page => detailTask is null
                ? new VersionsData(page.Items, page.NextCursor, null, view["cursor"])
                : await detailTask switch
                {
                    FunctionVersionDetail detail => new VersionsData(page.Items, page.NextCursor, detail, view["cursor"]),
                    ApiFailure failure => new ViewFailed(DashboardErrorMapper.Map(failure)),
                },
        };
    }

    private static async ValueTask<FunctionsViewData> SettingsAsync(TerraScaleClient client, string projectId, CancellationToken cancellationToken) =>
        await client.Projects.ListDatabasesAsync(projectId, cancellationToken) switch
        {
            IReadOnlyList<DatabaseInfo> databases => new SettingsData([.. databases.Where(static database => database.Tenant is null).Select(static database => database.Name)], null),
            ApiFailure failure => new SettingsData([], DashboardErrorMapper.Map(failure)),
        };

    private static (IReadOnlyList<T> Items, IReadOnlyList<string> MissingRegions) PartOf<T>(ListPageOutcome<T> outcome) => outcome switch
    {
        ItemPage<T> page => (page.Items, page.MissingRegions),
        ApiFailure => ([], []),
    };

    private static FunctionVersionSummary Summary(FunctionVersionDetail detail) => new(
        detail.Id, detail.Number, detail.State, detail.CreatedAt, detail.CreatedBy, detail.Language, detail.SizeBytes, detail.Origin,
        detail.HasSources, detail.ActiveIn, detail.CandidateIn, detail.Message, detail.SchemaMismatch);
}
