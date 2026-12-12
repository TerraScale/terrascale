namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string Stacks = """
        var web = new StackService("web", webImage, Port: 8080, ReadyPath: "/health/ready",
            Environment: new Dictionary<string, string> { ["API_URL"] = "http://api:8080" },
            DependsOn: ["api"]);
        var api = new StackService("api", apiImage);
        var spec = new StackSpec("practice", ["gru", "fra"], [web, api]);
        var deploy = new DeployStackRequest(spec, CreateOnly: true);
        Console.WriteLine(await client.Stacks.DeployAsync(projectId, spec.Name, deploy) switch
        {
            StackInfo target => $"{target.Status} {target.Version}",
            ApiFailure failure => $"{failure.Code} {failure.Message}",
        });
        """;

    public const string StackHealth = """
        Console.WriteLine(await client.Stacks.GetAsync(projectId, "practice") switch
        {
            StackInfo stack when stack.Version != expectedVersion => "Deployment changed",
            StackInfo { Error: { } message } => message,
            StackInfo { Status: "ready" } stack when stack.ActiveVersion == expectedVersion => stack.Url,
            StackInfo stack => string.Join(", ", stack.Regions.Select(
                r => $"{r.Region} {r.Ready}/{r.Desired} {r.Status}")),
            ApiFailure failure => $"{failure.Code} {failure.Message}",
        });
        """;
}
