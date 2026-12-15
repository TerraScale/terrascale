namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string AppManagement = """
        Console.WriteLine(await client.Apps.AddDomainAsync(projectId, "club.example.com", "/", "practice-club") switch
        {
            JsonElement domain => $"add the DNS record, then verify {domain.GetProperty("id")}",
            ApiFailure { StatusCode: 409 } => "host and path already routed",
            ApiFailure failure => failure.Message,
        });

        var service = await client.Apps.GetContainerAsync(projectId, "worker");
        if (service is not JsonElement current)
        {
            Console.WriteLine(service switch
            {
                ApiFailure error => error.Message,
                JsonElement => "Check the container status.",
            });
            return;
        }
        var image = Environment.GetEnvironmentVariable("WORKER_IMAGE") ?? "";
        Console.WriteLine(await client.Apps.DeployContainerAsync(projectId, "worker", image, current.GetProperty("version").GetInt64()) switch
        {
            JsonElement container => container.ToString(),
            ApiFailure failure => failure.Message,
        });

        Console.WriteLine(await client.Apps.GetContainerUsageAsync(projectId) switch
        {
            JsonElement usage => usage.ToString(),
            ApiFailure failure => failure.Code,
        });
        """;
}
