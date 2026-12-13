namespace TerraScale.Landing.Pages.Legal.Models;

public sealed record LegalDate(string Iso, string Display);

public sealed record LegalSectionItem(string Id, string Number, string Title);

public sealed record LegalSummaryFact(string Label, string Value);

public sealed record LegalCrossLink(string Direction, string Title, string Href);
