using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using TerraScale.Docs.Pages.Models;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

public static class DocsJsonLd
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ForPage(DocsPageEntry page, string origin, string ogImageUrl, string logoUrl)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentException.ThrowIfNullOrWhiteSpace(origin);
        ArgumentException.ThrowIfNullOrWhiteSpace(ogImageUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(logoUrl);

        var canonicalUrl = $"{origin}{page.Href}";
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("@context", "https://schema.org");
            writer.WriteStartArray("@graph");

            WriteTechArticle(writer, page, origin, canonicalUrl, ogImageUrl, logoUrl);
            WriteBreadcrumbs(writer, page, origin, canonicalUrl);

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan).Replace("</", "<\\/", StringComparison.Ordinal);
    }

    private static void WriteTechArticle(
        Utf8JsonWriter writer,
        DocsPageEntry page,
        string origin,
        string canonicalUrl,
        string ogImageUrl,
        string logoUrl)
    {
        writer.WriteStartObject();
        writer.WriteString("@type", "TechArticle");
        writer.WriteString("headline", page.MetaTitle);
        writer.WriteString("name", page.Title);
        writer.WriteString("description", page.Description);
        writer.WriteString("url", canonicalUrl);
        writer.WriteString("image", ogImageUrl);
        writer.WriteString("articleSection", page.Section);
        writer.WriteString("inLanguage", "en");

        writer.WriteStartObject("mainEntityOfPage");
        writer.WriteString("@type", "WebPage");
        writer.WriteString("@id", canonicalUrl);
        writer.WriteEndObject();

        writer.WriteStartObject("author");
        writer.WriteString("@type", "Organization");
        writer.WriteString("name", "TerraScale");
        writer.WriteString("url", origin);
        writer.WriteEndObject();

        writer.WriteStartObject("publisher");
        writer.WriteString("@type", "Organization");
        writer.WriteString("name", "TerraScale");
        writer.WriteString("url", origin);
        writer.WriteStartObject("logo");
        writer.WriteString("@type", "ImageObject");
        writer.WriteString("url", logoUrl);
        writer.WriteEndObject();
        writer.WriteEndObject();

        writer.WriteEndObject();
    }

    private static void WriteBreadcrumbs(Utf8JsonWriter writer, DocsPageEntry page, string origin, string canonicalUrl)
    {
        writer.WriteStartObject();
        writer.WriteString("@type", "BreadcrumbList");
        writer.WriteStartArray("itemListElement");

        WriteBreadcrumbItem(writer, 1, "TerraScale", $"{origin}/");
        WriteBreadcrumbItem(writer, 2, "Docs", $"{origin}{DashboardUrls.Docs}");
        if (page.Slug.Length > 0)
        {
            WriteBreadcrumbItem(writer, 3, page.Title, canonicalUrl);
        }

        writer.WriteEndArray();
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
}
