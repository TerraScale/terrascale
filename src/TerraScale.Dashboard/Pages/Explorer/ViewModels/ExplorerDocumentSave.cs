using System.Text.Json.Nodes;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public static class ExplorerDocumentSave
{
    private const string StaleEditorMessage = "This editor was opened before the console was updated. Reload the Explorer and make your edit again.";

    public static async ValueTask<ExplorerCommandOutcome> SaveAsync(
        CollectionClient collection,
        IReadOnlyList<string> include,
        UpdateDocumentInput input,
        DateTimeOffset? expected,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(include);
        ArgumentNullException.ThrowIfNull(input);
        var original = input.OriginalRaw.Length == 0
            ? null
            : ExplorerSamples.Parse(input.OriginalRaw) switch
            {
                JsonObject document => document,
                DocumentInputInvalid => null,
            };
        if (original is null)
        {
            return new ExplorerValidationFailed(StaleEditorMessage);
        }

        return ExplorerSamples.Parse(input.JsonRaw) switch
        {
            JsonObject edited => await WriteAsync(new SaveContext(collection, include, input, original, edited), expected, cancellationToken),
            DocumentInputInvalid invalid => new ExplorerValidationFailed(invalid.Message),
        };
    }

    private static async ValueTask<ExplorerCommandOutcome> WriteAsync(SaveContext save, DateTimeOffset? expected, CancellationToken cancellationToken)
    {
        if (string.Equals(save.Input.Mode, ExplorerRoutes.ReplaceMode, StringComparison.Ordinal))
        {
            var replaced = expected is { } version
                ? await save.Collection.UpsertAsync(save.Input.DocumentId, save.Edited, version, cancellationToken)
                : await save.Collection.UpsertAsync(save.Input.DocumentId, save.Edited, cancellationToken);
            return replaced switch
            {
                StoredDocument document => Saved(save, document, "Document replaced", "replaced with PUT"),
                ApiFailure failure => await FailedAsync(save, failure, cancellationToken),
            };
        }

        var patch = ExplorerRebase.Patch(save.Original, save.Edited);
        if (patch.IsEmpty)
        {
            return new ExplorerValidationFailed("Nothing changed in the editor, so there is nothing to save.");
        }

        var options = new UpdateOptions { ExpectedUpdatedAt = expected, Unset = patch.Unset.Count > 0 ? patch.Unset : null };
        return await save.Collection.UpdateAsync(save.Input.DocumentId, patch.Set, options, cancellationToken) switch
        {
            StoredDocument document => Saved(save, document, "Document updated", $"updated ({Fields(patch)})"),
            ApiFailure failure => await FailedAsync(save, failure, cancellationToken),
        };
    }

    private static ExplorerDocumentSaved Saved(SaveContext save, StoredDocument document, string title, string action) =>
        new(
            title,
            $"{save.Collection.Name}/{document.Id} {action} at {DashboardFormat.Time(document.UpdatedAt)}.",
            save.Collection.Name,
            new ExplorerEditorState(document, null, null));

    private static async ValueTask<ExplorerCommandOutcome> FailedAsync(SaveContext save, ApiFailure failure, CancellationToken cancellationToken)
    {
        if (!ExplorerVersion.IsConflict(failure))
        {
            return new ExplorerApiFailed(failure);
        }

        var id = save.Input.DocumentId;
        StoredDocument? latest = await save.Collection.GetAsync(id, cancellationToken) switch
        {
            StoredDocument document => document,
            ApiFailure => null,
        };
        if (latest is null)
        {
            return new ExplorerVersionConflict(ExplorerVersion.ConflictError(failure, save.Collection.Name, id, null), save.Collection.Name, null);
        }

        var rebased = ExplorerRebase.Rebase(save.Original, save.Edited, ExplorerSamples.EditableObject(latest, save.Include));
        return new ExplorerVersionConflict(
            ExplorerVersion.ConflictError(failure, save.Collection.Name, id, rebased.Summary),
            save.Collection.Name,
            new ExplorerEditorState(latest, rebased.Editor.ToJsonString(WorkspaceJson.Pretty), rebased.Summary));
    }

    private static string Fields(ExplorerPatch patch)
    {
        var parts = new List<string>(2);
        if (patch.Set.Count > 0)
        {
            parts.Add($"set {string.Join(", ", patch.Set.Select(static pair => pair.Key))}");
        }

        if (patch.Unset.Count > 0)
        {
            parts.Add($"removed {string.Join(", ", patch.Unset)}");
        }

        return string.Join("; ", parts);
    }

    private sealed record SaveContext(
        CollectionClient Collection,
        IReadOnlyList<string> Include,
        UpdateDocumentInput Input,
        JsonObject Original,
        JsonObject Edited);
}
