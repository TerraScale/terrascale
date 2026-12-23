using System.Globalization;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Functions.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Functions.ViewModels;

internal static partial class FunctionsViewModel
{
    internal static async ValueTask<ConsoleCommandOutcome> CreateAsync(TerraScaleClient client, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var name = form["name"];
        if (!FunctionsRoutes.IsValidName(name))
        {
            return new ConsoleInvalid("Check the function name", FunctionsRoutes.NameRule);
        }

        return await client.Functions.CreateAsync(projectId, new CreateFunctionRequest(name, FunctionCodeLanguage.JavaScript), cancellationToken) switch
        {
            FunctionDetail created => new ConsoleRedirected(FunctionsRoutes.FunctionUrl(projectId, created.Name, FunctionsView.Code)),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> ActivateAsync(TerraScaleClient client, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        if (Target(form) is not { } target || form["version"] is not { Length: > 0 } version)
        {
            return Refresh;
        }

        return await client.Functions.ActivateAsync(projectId, target.Function, new ActivateFunctionVersionRequest(version), target.Environment, cancellationToken) switch
        {
            FunctionEnvironmentState state => new ConsoleApplied(null, DashboardTones.Ok, $"v{state.Active?.Number} is now active in {state.Environment}.", "Version activated"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> TestAsync(TerraScaleClient client, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        if (Target(form) is not { } target || form["handler"] is not { Length: > 0 } handler)
        {
            return Refresh;
        }

        var text = form.Raw("event") is { Length: > 0 } posted ? posted : "{}";
        JsonElement payload;
        try
        {
            using var parsed = JsonDocument.Parse(text);
            payload = parsed.RootElement.Clone();
        }
        catch (JsonException error)
        {
            return new ConsoleInvalid("Check the event", error.LineNumber is { } line
                ? $"The event is not valid JSON near line {(line + 1).ToString(CultureInfo.InvariantCulture)}."
                : "The event is not valid JSON.");
        }

        var request = new TestFunctionRequest(payload, form["dryRun"] == "true", target.Environment, form["version"] is { Length: > 0 } version ? version : null);
        return await client.Functions.TestAsync(projectId, target.Function, handler, request, cancellationToken) switch
        {
            FunctionTestResult result => new ConsoleRedirected(FunctionsRoutes.FunctionUrl(projectId, target.Function, FunctionsView.Invocations, target.Environment, (FunctionsRoutes.InvocationQuery, result.Invocation.Id))),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> ChangeDataAccessAsync(TerraScaleClient client, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        if (Target(form) is not { } target)
        {
            return Refresh;
        }

        var found = await client.Functions.GetAsync(projectId, target.Function, cancellationToken);
        if (found is not FunctionDetail function)
        {
            return found switch
            {
                FunctionDetail => Refresh,
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        var databases = await client.Projects.ListDatabasesAsync(projectId, cancellationToken);
        if (databases is not IReadOnlyList<DatabaseInfo> listed)
        {
            return databases switch
            {
                IReadOnlyList<DatabaseInfo> => Refresh,
                ApiFailure failure => new ConsoleApiFailed(failure),
            };
        }

        var shown = listed.Where(static database => database.Tenant is null).Select(static database => database.Name).ToHashSet(StringComparer.Ordinal);
        List<FunctionGrant> grants = [.. function.Grants.Where(grant => grant.Kind != FunctionGrantKind.Database || !shown.Contains(grant.Name))];
        foreach (var name in shown.Order(StringComparer.Ordinal))
        {
            var access = form[FunctionsRoutes.DataAccessField + name];
            if (access is "read" or "write")
            {
                grants.Add(new FunctionGrant(FunctionGrantKind.Database, name, access == "write" ? FunctionGrantAccess.Write : FunctionGrantAccess.Read));
            }
        }

        return await client.Functions.UpdateAsync(projectId, target.Function, new UpdateFunctionRequest(grants), cancellationToken) switch
        {
            FunctionDetail => new ConsoleApplied(null, DashboardTones.Ok, "The next call uses the new access.", "Data access saved"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    internal static async ValueTask<ConsoleCommandOutcome> DeleteAsync(TerraScaleClient client, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        if (Target(form) is not { } target)
        {
            return Refresh;
        }

        return await client.Functions.DeleteAsync(projectId, target.Function, cancellationToken) switch
        {
            FunctionSummary => new ConsoleRedirected(FunctionsRoutes.ListUrl(projectId)),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static ConsoleCommandOutcome Refresh => new ConsoleInvalid("Refresh the page", "The page changed since it was loaded. Refresh it and try again.");

    private static (string Function, string Environment)? Target(DashboardForm form) =>
        FunctionsRoutes.IsValidName(form["fn"])
            ? (form["fn"], form["env"] is { Length: > 0 } environment ? environment : FunctionsRoutes.Production)
            : null;
}
