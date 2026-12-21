using System.Text;
using TerraScale.Docs.Pages.ViewModels;
using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Discovery;

[ExcludeFromDescription]
public sealed class LlmsTxtEndpoint(ServerConfig config) : EndpointWithoutRequest<IResult>
{
    private const string ContentType = "text/plain; charset=utf-8";
    private const string CacheControlValue = "public, max-age=3600";

    public override void Configure()
    {
        Route("/llms.txt");
        Verbs(HttpMethods.Get, HttpMethods.Head);
        AllowAnonymous();
        ExcludeFromOpenApi();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var payload = BuildPayload(config.PublicUrl);
        var response = HttpContext.Response;
        response.Headers.CacheControl = CacheControlValue;
        response.Headers.Vary = "Accept-Encoding";
        if (HttpMethods.IsHead(HttpContext.Request.Method))
        {
            response.ContentType = ContentType;
            response.ContentLength = payload.Length;
            return ValueTask.FromResult(Results.Empty);
        }

        return ValueTask.FromResult(Results.Bytes(payload, ContentType));
    }

    private static byte[] BuildPayload(string publicUrl)
    {
        var origin = string.IsNullOrWhiteSpace(publicUrl)
            ? "https://terrascale.tech"
            : publicUrl.TrimEnd('/');
        var builder = new StringBuilder(4096);
        builder.AppendLine("# TerraScale");
        builder.AppendLine();
        builder.AppendLine("> Multi-region document database with built-in auth, isolated database files, snapshots, WAL, live queries, files, webhooks, and free repeat reads across GRU (São Paulo), FRA (Frankfurt), SJC (San Jose), and IAD (Ashburn, Virginia).");
        builder.AppendLine();
        builder.AppendLine("TerraScale provides typed and schemaless collections with real foreign keys, parameterized queries, full-text and filtered vector search, Server-Sent Events live queries, project file buckets, HMAC-signed webhooks, and first-party SDKs for .NET, TypeScript, Go, and Rust.");
        builder.AppendLine();
        builder.AppendLine("## Documentation");
        builder.AppendLine();
        foreach (var group in DocsCatalog.Groups)
        {
            builder.Append("### ").AppendLine(group.Name);
            foreach (var page in group.Pages)
            {
                builder.Append("- [")
                    .Append(page.Title)
                    .Append("](")
                    .Append(origin)
                    .Append(page.Href)
                    .Append("): ")
                    .AppendLine(page.Summary);
            }

            builder.AppendLine();
        }

        builder.AppendLine("## API & Discovery");
        builder.AppendLine();
        builder.Append("- [Interactive API Reference](").Append(origin).AppendLine("/api/docs/): REST API documentation powered by OpenAPI 3.1.");
        builder.Append("- [OpenAPI 3.1 Specification](").Append(origin).AppendLine("/openapi/terrascale.json): Machine-readable API schema.");
        builder.Append("- [Service Discovery](").Append(origin).AppendLine("/discovery): Public service endpoints, regions, and capabilities.");
        builder.Append("- [Live Regions](").Append(origin).AppendLine("/regions): Active regions and replication latency.");
        builder.AppendLine();
        builder.AppendLine("## Legal & Trust");
        builder.AppendLine();
        builder.Append("- [Security](").Append(origin).AppendLine("/security): Architecture, encryption, isolation, and disclosure policy.");
        builder.Append("- [Privacy Policy](").Append(origin).AppendLine("/privacy): Data handling and retention commitments.");
        builder.Append("- [Terms of Service](").Append(origin).AppendLine("/terms): Service terms and acceptable use.");
        return Encoding.UTF8.GetBytes(builder.ToString().ReplaceLineEndings("\n"));
    }
}
