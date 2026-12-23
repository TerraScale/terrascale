namespace TerraScale.Dashboard.Pages.Shell.Models;

public sealed record PaletteResource(string Kind, string Label, string Note, string Href)
{
    public const string Database = "database";
    public const string Collection = "collection";
}
