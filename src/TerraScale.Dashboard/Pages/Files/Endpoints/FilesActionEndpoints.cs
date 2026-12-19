using TerraScale.Dashboard.Pages.Files.Models;
using TerraScale.Dashboard.Pages.Files.ViewModels;
using TerraScale.Dashboard.Pages.Files.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Files.Endpoints;

public abstract class FilesActionEndpoint(DashboardTabScopes scopes, FilesViewModel viewModel) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => FilesRoutes.Key;

    protected FilesViewModel ViewModel => viewModel;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var creatingBucket = this is BucketCreateEndpoint;
        var bucket = creatingBucket ? form["name"] : form[FilesRoutes.BucketField];
        if (!SchemaForms.IsName(bucket))
        {
            return WorkspaceResponses.Invalid("Use up to 63 lowercase letters, numbers or underscores for the bucket name. Start with a letter.");
        }

        var prefix = FilesRoutes.PrefixOf(view);
        var cursor = FilesRoutes.CursorOf(view);
        var render = FilesRenderer.For(viewModel, scope, bucket, prefix, cursor);
        var outcome = await ExecuteCommandAsync(FilesFor(scope, projectId), projectId, bucket, form, cancellationToken);
        return outcome switch
        {
            FilesRedirected redirected => DatastarResults.Redirect(redirected.Url),
            FilesMutated { UploadedKey: { Length: > 0 } uploadedKey } mutated => DatastarResults.Stream(async (writer, ct) =>
            {
                var model = await FilesRenderer.RenderModelAsync(viewModel, writer, scope, bucket, prefix, cursor, null, null, ct);
                if (mutated.ResetUpload)
                {
                    await DashboardResponses.ResetFormAsync(writer, FilesRoutes.UploadFormId(projectId, bucket), ct);
                }

                var listed = model.Detail is { Error: null } detail
                    && string.Equals(detail.Name, bucket, StringComparison.Ordinal)
                    && detail.Objects.Any(item => string.Equals(item.Key, uploadedKey, StringComparison.Ordinal));
                var message = model.Detail is { Error: null } && !listed
                    ? $"{mutated.Message} It is not on the page currently shown."
                    : mutated.Message;
                await DashboardResponses.PatchToastAsync(writer, DashboardTones.Ok, message, mutated.Title, ct);
            }),
            FilesMutated mutated => WorkspaceResponses.Success(mutated.Title, mutated.Message, render, mutated.ResetUpload ? FilesRoutes.UploadFormId(projectId, bucket) : null),
            FilesValidationFailed invalid => WorkspaceResponses.Invalid(invalid.Message),
            FilesApiFailed failed when creatingBucket => DashboardErrorMapper.Toast(failed.Failure),
            FilesApiFailed failed => WorkspaceResponses.Failure(failed.Failure, render),
            FilesOverwriteNeeded overwrite => DatastarResults.Stream(async (writer, ct) =>
            {
                await writer.PatchComponentAsync<FilesReplacePrompt>(
                    DashboardResponses.Parameters(
                        (nameof(FilesReplacePrompt.Bucket), overwrite.Bucket),
                        (nameof(FilesReplacePrompt.Key), overwrite.Key)),
                    $"#{FilesRoutes.UploadFormId(projectId, overwrite.Bucket)} #{FilesRoutes.ReplaceSlotId}",
                    DatastarPatchMode.Replace,
                    ct);
                await DashboardResponses.PatchToastAsync(writer, DashboardTones.Warn, $"{overwrite.Key} already exists in {overwrite.Bucket}. Confirm replacement to overwrite.", "Object exists", ct);
            }),
        };
    }

    protected virtual FilesClient FilesFor(DashboardTabScope scope, string projectId) => scope.Client.Files(projectId);

    protected abstract ValueTask<FilesCommandOutcome> ExecuteCommandAsync(
        FilesClient files,
        string projectId,
        string bucket,
        DashboardForm form,
        CancellationToken cancellationToken);
}

public sealed class BucketCreateEndpoint(DashboardTabScopes scopes, FilesViewModel viewModel) : FilesActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "buckets/create";

    protected override ValueTask<FilesCommandOutcome> ExecuteCommandAsync(
        FilesClient files,
        string projectId,
        string bucket,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        FilesViewModel.CreateBucketAsync(files, projectId, bucket, cancellationToken);
}

public sealed class BucketDeleteEndpoint(DashboardTabScopes scopes, FilesViewModel viewModel) : FilesActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "buckets/delete";

    protected override ValueTask<FilesCommandOutcome> ExecuteCommandAsync(
        FilesClient files,
        string projectId,
        string bucket,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        FilesViewModel.DeleteBucketAsync(files, projectId, bucket, cancellationToken);
}

public sealed class ObjectUploadEndpoint(DashboardTabScopes scopes, DashboardSdkFactory sdk, FilesViewModel viewModel)
    : FilesActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "objects/upload";

    protected override FilesClient FilesFor(DashboardTabScope scope, string projectId) => sdk.ForUpload(HttpContext).Files(projectId);

    protected override async ValueTask<FilesCommandOutcome> ExecuteCommandAsync(
        FilesClient files,
        string projectId,
        string bucket,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var upload = HttpContext.Request.HasFormContentType
            ? (await HttpContext.Request.ReadFormAsync(cancellationToken)).Files.GetFile("file")
            : null;
        return await ViewModel.UploadObjectAsync(
            files,
            new UploadObjectInput(bucket, form.Raw("key"), form.Raw(FilesRoutes.PrefixField), form.Raw(FilesRoutes.ReplaceField), form.Raw(FilesRoutes.CursorField), upload),
            cancellationToken);
    }
}

public sealed class ObjectDeleteEndpoint(DashboardTabScopes scopes, FilesViewModel viewModel) : FilesActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "objects/delete";

    protected override ValueTask<FilesCommandOutcome> ExecuteCommandAsync(
        FilesClient files,
        string projectId,
        string bucket,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        FilesViewModel.DeleteObjectAsync(files, new DeleteObjectInput(bucket, form.Raw("key")), cancellationToken);
}
