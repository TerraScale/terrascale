using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Explorer.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Explorer.Endpoints;

public sealed class ExplorerImportEndpoint(DashboardTabScopes scopes, ExplorerViewModel viewModel) : ExplorerDocumentEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "import";

    protected override ValueTask<ExplorerCommandOutcome> ExecuteCommandAsync(
        TerraScaleClient sdk,
        string projectId,
        ExplorerState state,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        ExplorerWrites.ImportAsync(
            sdk,
            projectId,
            state,
            form.Raw(ExplorerImport.FieldName),
            form[ExplorerImport.SourceField],
            cancellationToken);
}
