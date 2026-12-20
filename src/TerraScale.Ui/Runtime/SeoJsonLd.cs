using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TerraScale.Ui.Runtime;

public static class SeoJsonLd
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string LandingGraph(Uri origin, string imageUrl)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentException.ThrowIfNullOrWhiteSpace(imageUrl);
        var authority = NormalizeAuthority(origin);
        var homeUrl = authority + "/";
        var organizationId = authority + "/#organization";
        var websiteId = authority + "/#website";
        var softwareId = authority + "/#software";
        var logoUrl = ResolveAbsolute(origin, "/assets/icon-512.png");
        var resolvedImage = ResolveAbsolute(origin, imageUrl);

        return WriteGraph(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("@type", "Organization");
            writer.WriteString("@id", organizationId);
            writer.WriteString("name", "TerraScale");
            writer.WriteString("url", homeUrl);
            writer.WritePropertyName("logo");
            writer.WriteStartObject();
            writer.WriteString("@type", "ImageObject");
            writer.WriteString("url", logoUrl);
            writer.WriteNumber("width", 512);
            writer.WriteNumber("height", 512);
            writer.WriteEndObject();
            writer.WriteString("email", "support@terrascale.tech");
            writer.WriteEndObject();

            writer.WriteStartObject();
            writer.WriteString("@type", "WebSite");
            writer.WriteString("@id", websiteId);
            writer.WriteString("url", homeUrl);
            writer.WriteString("name", "TerraScale");
            writer.WriteString("description", "Multi-region document database with built-in auth and free repeat reads.");
            writer.WritePropertyName("publisher");
            writer.WriteStartObject();
            writer.WriteString("@id", organizationId);
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WriteStartObject();
            writer.WriteString("@type", "SoftwareApplication");
            writer.WriteString("@id", softwareId);
            writer.WriteString("name", "TerraScale");
            writer.WriteString("applicationCategory", "DeveloperApplication");
            writer.WriteString("operatingSystem", "Linux, macOS, Windows, Web");
            writer.WriteString("url", homeUrl);
            writer.WriteString("image", resolvedImage);
            writer.WriteString("description", "Multi-region document database with built-in auth, isolated database files, snapshots, WAL, live queries, files, webhooks, and free repeat reads.");
            writer.WritePropertyName("publisher");
            writer.WriteStartObject();
            writer.WriteString("@id", organizationId);
            writer.WriteEndObject();
            writer.WritePropertyName("offers");
            writer.WriteStartObject();
            writer.WriteString("@type", "Offer");
            writer.WriteString("price", "0");
            writer.WriteString("priceCurrency", "USD");
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    public static string DocsGraph(Uri origin, string url, string title, string description, string section)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(section);

        var authority = NormalizeAuthority(origin);
        var homeUrl = authority + "/";
        var docsUrl = authority + "/docs";
        var organizationId = authority + "/#organization";
        var pageUrl = ResolveAbsolute(origin, url);
        var isDocsRoot = string.Equals(pageUrl.TrimEnd('/'), docsUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

        return WriteGraph(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("@type", "TechArticle");
            writer.WriteString("@id", pageUrl + "#article");
            writer.WriteString("headline", title);
            writer.WriteString("description", description);
            writer.WriteString("url", pageUrl);
            writer.WriteString("mainEntityOfPage", pageUrl);
            if (!string.IsNullOrWhiteSpace(section))
            {
                writer.WriteString("articleSection", section);
            }

            writer.WriteString("inLanguage", "en");
            WriteOrganizationRef(writer, "author", organizationId, homeUrl);
            WriteOrganizationRef(writer, "publisher", organizationId, homeUrl);
            writer.WriteEndObject();

            writer.WriteStartObject();
            writer.WriteString("@type", "BreadcrumbList");
            writer.WriteString("@id", pageUrl + "#breadcrumb");
            writer.WritePropertyName("itemListElement");
            writer.WriteStartArray();
            WriteBreadcrumbItem(writer, 1, "TerraScale", homeUrl);
            WriteBreadcrumbItem(writer, 2, "Docs", docsUrl);
            if (!isDocsRoot)
            {
                WriteBreadcrumbItem(writer, 3, title, pageUrl);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    public static string SanitizeForScript(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return json.Replace("</", "<\\/", StringComparison.Ordinal);
    }

    private static string WriteGraph(Action<Utf8JsonWriter> writeItems)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("@context", "https://schema.org");
            writer.WritePropertyName("@graph");
            writer.WriteStartArray();
            writeItems(writer);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return SanitizeForScript(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static void WriteOrganizationRef(Utf8JsonWriter writer, string propertyName, string organizationId, string homeUrl)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStartObject();
        writer.WriteString("@type", "Organization");
        writer.WriteString("@id", organizationId);
        writer.WriteString("name", "TerraScale");
        writer.WriteString("url", homeUrl);
        writer.WriteEndObject();
    }

    private static void WriteBreadcrumbItem(Utf8JsonWriter writer, int position, string name, string itemUrl)
    {
        writer.WriteStartObject();
        writer.WriteString("@type", "ListItem");
        writer.WriteNumber("position", position);
        writer.WriteString("name", name);
        writer.WriteString("item", itemUrl);
        writer.WriteEndObject();
    }

    private static string NormalizeAuthority(Uri origin)
    {
        if (!origin.IsAbsoluteUri)
        {
            throw new ArgumentException("Origin must be an absolute URI.", nameof(origin));
        }

        return origin.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    private static string ResolveAbsolute(Uri origin, string target)
    {
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute))
        {
            return absolute.AbsoluteUri;
        }

        return new Uri(origin, target).AbsoluteUri;
    }
}
