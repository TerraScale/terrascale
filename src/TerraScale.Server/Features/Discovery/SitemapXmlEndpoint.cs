using System.Text;
using System.Xml;
using TerraScale.Docs.Pages.ViewModels;
using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Discovery;

[ExcludeFromDescription]
public sealed class SitemapXmlEndpoint(ServerConfig config) : EndpointWithoutRequest<IResult>
{
    private const string ContentType = "application/xml; charset=utf-8";
    private const string CacheControlValue = "public, max-age=3600";
    private const string SitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly XmlWriterSettings WriterSettings = new()
    {
        Encoding = Utf8NoBom,
        Indent = true,
        NewLineChars = "\n",
        OmitXmlDeclaration = false,
    };

    public override void Configure()
    {
        Route("/sitemap.xml");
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
        using var stream = new MemoryStream(4096);
        using (var writer = XmlWriter.Create(stream, WriterSettings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("urlset", SitemapNamespace);

            WriteUrl(writer, origin + "/", "weekly", "1.0");
            foreach (var page in DocsCatalog.All)
            {
                var priority = page.Slug.Length == 0 ? "0.9" : "0.8";
                WriteUrl(writer, origin + page.Href, "weekly", priority);
            }

            WriteUrl(writer, origin + "/api/docs/", "weekly", "0.8");
            WriteUrl(writer, origin + "/security", "monthly", "0.5");
            WriteUrl(writer, origin + "/terms", "monthly", "0.3");
            WriteUrl(writer, origin + "/privacy", "monthly", "0.3");

            writer.WriteEndElement();
            writer.WriteEndDocument();
        }

        return stream.ToArray();
    }

    private static void WriteUrl(XmlWriter writer, string location, string changeFrequency, string priority)
    {
        writer.WriteStartElement("url", SitemapNamespace);
        writer.WriteElementString("loc", SitemapNamespace, location);
        writer.WriteElementString("changefreq", SitemapNamespace, changeFrequency);
        writer.WriteElementString("priority", SitemapNamespace, priority);
        writer.WriteEndElement();
    }
}
