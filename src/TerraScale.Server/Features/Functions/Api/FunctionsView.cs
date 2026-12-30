using TerraScale.Server.Features.Functions.History;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public sealed record FunctionsHttpSettings(string? Domain)
{
    public const string DomainVariable = "TS_FUNCTIONS_DOMAIN";

    public const string Separator = "--";

    public static FunctionsHttpSettings FromEnvironment() =>
        new(Environment.GetEnvironmentVariable(DomainVariable)?.Trim().TrimEnd('.').ToLowerInvariant() is { Length: > 0 } domain ? domain : null);

    public string? Host(string projectId, string function) =>
        Domain is null ? null : $"{function}{Separator}{projectId.ToLowerInvariant()}.{Domain}";

    public static int MaxFunctionName(string projectId) => FunctionService.MaxHostLabel - Separator.Length - projectId.Length;
}

public sealed class FunctionsView(FunctionService functions, FunctionDeployments deployments, FunctionHistory history, FunctionsHttpSettings http, ServerConfig server)
{
    public async ValueTask<FunctionResult<FunctionSummary>> SummaryAsync(FunctionRecord function, ProjectTotals totals, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(totals);
        var production = await deployments.DeploymentAsync(function.ProjectId, function.Name, FunctionNames.Production, cancellationToken);
        if (production is not DeploymentRecord deployment)
        {
            return FunctionProblem.Of(production);
        }

        var handlers = await HandlersAsync(function, deployment.ActiveVersionId, cancellationToken);
        return Summary(function, deployment, handlers, totals);
    }

    public ValueTask<ProjectTotals> TotalsAsync(string projectId, string? function, CancellationToken cancellationToken) =>
        history.TotalsAsync(projectId, function, cancellationToken);

    public async ValueTask<FunctionResult<FunctionDetail>> DetailAsync(FunctionRecord function, CancellationToken cancellationToken)
    {
        var totalsTask = TotalsAsync(function.ProjectId, function.Name, cancellationToken).AsTask();
        var issuesTask = history.IssuesAsync(function.ProjectId, function.Name, cancellationToken).AsTask();
        var failuresTask = history.ListAsync(function.ProjectId, function.Name, new HistoryFilter("failed", null, null, null, null, null, null), null, 1, cancellationToken).AsTask();
        await Task.WhenAll(totalsTask, issuesTask, failuresTask);
        var totals = await totalsTask;
        var issues = await issuesTask;
        var failures = await failuresTask;
        var listed = await deployments.EnvironmentsAsync(function.ProjectId, cancellationToken);
        if (listed is not IReadOnlyList<EnvironmentRecord> environments)
        {
            return FunctionProblem.Of(listed);
        }

        var states = new List<EnvironmentState>(environments.Count);
        DeploymentRecord? production = null;
        IReadOnlyList<HandlerRecord> productionHandlers = [];
        foreach (var environment in environments)
        {
            var found = await deployments.DeploymentAsync(function.ProjectId, function.Name, environment.Name, cancellationToken);
            if (found is not DeploymentRecord deployment)
            {
                return FunctionProblem.Of(found);
            }

            var handlers = await HandlersAsync(function, deployment.ActiveVersionId, cancellationToken);
            states.Add(State(function, environment, deployment, handlers, totals));
            if (environment.Name == FunctionNames.Production)
            {
                production = deployment;
                productionHandlers = handlers;
            }
        }

        production ??= new DeploymentRecord(function.ProjectId, function.Name, FunctionNames.Production, null, 0, null, null, false, [], function.CreatedAt);
        var summary = Summary(function, production, productionHandlers, totals);
        return new FunctionDetail(
            summary.Name, summary.Language, summary.CreatedAt, summary.UpdatedAt, summary.Handlers, summary.Production, summary.Health,
            summary.Invocations24h, summary.Errors24h, summary.DeletedAt, function.Description, function.Grants, states,
            new IssueCount(issues.Items.Count(static issue => issue.Status == "open")), failures.Items.Count > 0 ? failures.Items[0] : null,
            [.. totals.MissingRegions.Union(issues.MissingRegions ?? []).Union(failures.MissingRegions ?? []).Order(StringComparer.Ordinal)]);
    }

    public async ValueTask<FunctionResult<EnvironmentState>> StateAsync(FunctionRecord function, EnvironmentRecord environment, CancellationToken cancellationToken)
    {
        var found = await deployments.DeploymentAsync(function.ProjectId, function.Name, environment.Name, cancellationToken);
        if (found is not DeploymentRecord deployment)
        {
            return FunctionProblem.Of(found);
        }

        var totals = await TotalsAsync(function.ProjectId, function.Name, cancellationToken);
        return State(function, environment, deployment, await HandlersAsync(function, deployment.ActiveVersionId, cancellationToken), totals) with { MissingRegions = totals.MissingRegions };
    }

    private EnvironmentState State(FunctionRecord function, EnvironmentRecord environment, DeploymentRecord deployment, IReadOnlyList<HandlerRecord> handlers, ProjectTotals totals) =>
        new(
            environment.Name,
            deployment.ActiveVersionId is { } active ? new VersionRef(active, deployment.ActiveNumber) : null,
            deployment.Candidate is { } candidate ? new CandidateState(new VersionRef(candidate.VersionId, candidate.Number), candidate.Percent, candidate.HaltedAt, candidate.HaltReason) : null,
            [.. handlers.Select(handler => Handler(function, environment, deployment, handler, totals.LastRuns.GetValueOrDefault((function.Name, environment.Name, handler.Name))))],
            deployment.TriggersPaused);

    public async ValueTask<FunctionResult<IReadOnlyList<VersionSummary>>> VersionsAsync(FunctionRecord function, CancellationToken cancellationToken)
    {
        var listed = await functions.VersionsAsync(function, cancellationToken);
        if (listed is not IReadOnlyList<VersionRecord> versions)
        {
            return FunctionProblem.Of(listed);
        }

        var found = await deployments.DeploymentsAsync(function.ProjectId, function.Name, cancellationToken);
        if (found is not IReadOnlyList<DeploymentRecord> all)
        {
            return FunctionProblem.Of(found);
        }

        return versions.Select(version => VersionSummaryOf(version, all)).ToList();
    }

    public async ValueTask<FunctionResult<VersionDetail>> VersionAsync(FunctionRecord function, VersionRecord version, CancellationToken cancellationToken)
    {
        var found = await deployments.DeploymentsAsync(function.ProjectId, function.Name, cancellationToken);
        if (found is not IReadOnlyList<DeploymentRecord> all)
        {
            return FunctionProblem.Of(found);
        }

        var summary = VersionSummaryOf(version, all);
        return new VersionDetail(
            summary.Id, summary.Number, summary.State, summary.CreatedAt, summary.CreatedBy, summary.Message, summary.Language, summary.SizeBytes,
            summary.Origin, summary.HasSources, summary.ActiveIn, summary.CandidateIn, summary.SchemaMismatch,
            version.State == "ready" ? [] : version.Diagnostics, version.Manifest, version.Parts, version.Build);
    }

    public static VersionSummary VersionSummaryOf(VersionRecord version, IReadOnlyList<DeploymentRecord> deployments) =>
        new(
            version.Id, version.Number, version.State, version.CreatedAt, version.CreatedBy, version.Message, version.Language, version.SizeBytes,
            version.Origin, version.HasSources,
            [.. deployments.Where(deployment => deployment.ActiveVersionId == version.Id).Select(static deployment => deployment.Environment)],
            [.. deployments.Where(deployment => deployment.Candidate?.VersionId == version.Id).Select(static deployment => deployment.Environment)],
            null);

    private async ValueTask<IReadOnlyList<HandlerRecord>> HandlersAsync(FunctionRecord function, string? versionId, CancellationToken cancellationToken)
    {
        if (versionId is null)
        {
            return [];
        }

        return await functions.VersionAsync(function, versionId, cancellationToken) switch
        {
            VersionRecord version => version.Handlers,
            FunctionProblem => [],
        };
    }

    private static FunctionSummary Summary(FunctionRecord function, DeploymentRecord production, IReadOnlyList<HandlerRecord> handlers, ProjectTotals totals)
    {
        var (invocations, errors) = totals.Counts.GetValueOrDefault((function.Name, FunctionNames.Production));
        return new(
            function.Name, function.Language, function.CreatedAt, function.UpdatedAt,
            [.. handlers.Select(static handler => new HandlerSummary(handler.Name, handler.Trigger))],
            new ProductionState(production.ActiveVersionId is { } active ? new VersionRef(active, production.ActiveNumber) : null, production.ActivatedAt),
            Health(production, invocations, errors), invocations, errors, function.DeletedAt);
    }

    private static string Health(DeploymentRecord production, long invocations, long errors) =>
        production.ActiveVersionId is null ? "never_run"
        : production.TriggersPaused ? "paused"
        : errors > 0 && errors * 2 >= invocations ? "failing"
        : "healthy";

    private HandlerState Handler(FunctionRecord function, EnvironmentRecord environment, DeploymentRecord deployment, HandlerRecord handler, HistoryLastRunRow? lastRun) =>
        new(
            handler.Name, handler.Trigger, lastRun?.StartedAt, lastRun?.Status, null, null, null,
            handler.Trigger == "http" && environment.Name == FunctionNames.Production
                ? http.Host(function.ProjectId, function.Name) is { } host
                    ? "https://" + host + (handler.Path ?? "/")
                    : !string.IsNullOrWhiteSpace(server.PublicUrl)
                        ? server.PublicUrl.TrimEnd('/') + "/fn/" + function.ProjectId + "/" + function.Name + (handler.Path ?? "/")
                        : null
                : null,
            handler.Trigger == "call" ? function.Name + "." + handler.Name : null,
            deployment.TriggersPaused || deployment.PausedTriggers.Contains(handler.Name, StringComparer.Ordinal),
            handler.Access);
}
