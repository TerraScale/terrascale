using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.Models;

public sealed record DocsHeading(int Level, string Id, string Text);

public sealed record DocsPageEntry(
    string Slug,
    string Title,
    string Section,
    string Summary,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type ComponentType,
    string? Label = null)
{
    public string NavLabel => Label ?? Title;

    public string Href => Slug.Length == 0 ? DashboardUrls.Docs : $"{DashboardUrls.Docs}/{Slug}";

    public string DocumentTitle => Slug.Length == 0 ? "TerraScale Docs: hosted document database" : $"{Title} · TerraScale Docs";
}

public sealed record DocsSectionGroup(string Name, IReadOnlyList<DocsPageEntry> Pages);

public sealed record DocsSearchHit(string Title, string Section, string Href, string Snippet);

public sealed record DocsPageContent(
    DocsPageEntry Page,
    IReadOnlyList<DocsHeading> Headings,
    string Text,
    MarkupString BodyHtml,
    string ArticleHtml,
    string TocHtml);

public sealed record DocsPageFound(DocsPageEntry Page);

public sealed record DocsPageMissing(string Slug);

public readonly union DocsLookupOutcome(DocsPageFound, DocsPageMissing);

public sealed record DocsTarget(string Slug, string Hash);
