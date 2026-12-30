namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string AppManagement = """
        Console.WriteLine(await client.Apps.AddDomainAsync(projectId, "club.example.com", "/", "practice-club") switch
        {
            AppDomainInfo domain => $"add the DNS record, then verify {domain.Id}",
            ApiFailure { StatusCode: 409 } => "host and path already routed",
            ApiFailure failure => failure.Message,
        });
        """;
}
