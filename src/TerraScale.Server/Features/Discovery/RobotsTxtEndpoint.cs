using System.Text;
using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Discovery;

[ExcludeFromDescription]
public sealed class RobotsTxtEndpoint(ServerConfig config) : EndpointWithoutRequest<IResult>
{
    private const string ContentType = "text/plain; charset=utf-8";

    public override void Configure()
    {
        Route("/robots.txt");
        Verbs(HttpMethods.Get, HttpMethods.Head);
        AllowAnonymous();
        ExcludeFromOpenApi();
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(DiscoveryText.Send(HttpContext, BuildPayload(DiscoveryText.Origin(config)), ContentType));

    private static byte[] BuildPayload(string origin)
    {
        var text = $"""
            User-agent: *
            Allow: /
            Disallow: /app
            Disallow: /app/
            Disallow: /login
            Disallow: /register
            Disallow: /logout
            Disallow: /forgot-password
            Disallow: /reset-password
            Disallow: /verify-email
            Disallow: /auth/
            Disallow: /oauth/
            Disallow: /billing/
            Disallow: /projects/
            Disallow: /databases/
            Disallow: /buckets/
            Disallow: /webhooks/
            Disallow: /audit/
            Disallow: /events
            Disallow: /analytics/
            Disallow: /internal/

            Sitemap: {origin}/sitemap.xml
            """;
        return Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n") + "\n");
    }
}
