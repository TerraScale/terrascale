using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer;

public sealed class ExplorerImportEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : ExplorerDocumentEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "import";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        CollectionClient collection,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var input = ExplorerImport.Parse(form.Raw(ExplorerImport.FieldName));
        return input switch
        {
            ImportBatch batch => Imported(await collection.BulkInsertAsync(batch.Documents, cancellationToken), collection.Name, batch, render),
            DocumentInputInvalid invalid => WorkspaceResponses.Invalid(invalid.Message),
        };
    }

    private static DatastarResponse Imported(BulkInsertOutcome outcome, string collection, ImportBatch batch, WorkspaceRender render) => outcome switch
    {
        BulkInsertResponse inserted => WorkspaceResponses.Success(
            "Documents imported",
            $"Inserted {DashboardFormat.Count(inserted.Count)} {(inserted.Count == 1 ? "document" : "documents")} from {batch.Format} into {collection} in one atomic bulk insert.",
            render,
            ExplorerView.ImportFormId),
        ApiFailure failure => WorkspaceResponses.Failure(failure, render),
    };
}
