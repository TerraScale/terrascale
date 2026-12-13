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

        var bucket = form[FilesRoutes.BucketField] is { Length: > 0 } posted ? posted : form["name"];
        if (FilesViewModel.BucketError(bucket) is { } invalidBucket)
        {
            return WorkspaceResponses.Invalid(invalidBucket.Message);
        }

        var render = FilesRenderer.For(viewModel, scope, bucket, FilesRoutes.PrefixOf(view), FilesRoutes.CursorOf(view));
        var isSlideOver = string.Equals(form[FilesRoutes.UploadSourceField], FilesRoutes.SlideOverSource, StringComparison.Ordinal);
        var outcome = await ExecuteCommandAsync(FilesFor(scope, projectId), projectId, bucket, form, cancellationToken);
        return outcome switch
        {
            FilesRedirected redirected => DatastarResults.Redirect(redirected.Url),
            FilesMutated mutated when mutated.ResetUpload && isSlideOver =>
                WorkspaceResponses.Success(mutated.Title, mutated.Message, render)
                    .Then((writer, ct) => CloseSlideOverAsync(writer, FilesRoutes.UploadSlideOverId(projectId, bucket), ct)),
            FilesMutated mutated => WorkspaceResponses.Success(mutated.Title, mutated.Message, render, mutated.ResetUpload ? FilesRoutes.UploadFormId(projectId, bucket) : null),
            FilesValidationFailed invalid => WorkspaceResponses.Invalid(invalid.Message),
            FilesApiFailed failed => WorkspaceResponses.Failure(failed.Failure, render),
            FilesOverwriteNeeded overwrite => DatastarResults.Stream(async (writer, ct) =>
            {
                var containerId = isSlideOver
                    ? FilesRoutes.UploadSlideOverId(projectId, overwrite.Bucket)
                    : FilesRoutes.UploadFormId(projectId, overwrite.Bucket);
                var slotId = isSlideOver ? FilesRoutes.SlideOverReplaceSlotId : FilesRoutes.ReplaceSlotId;
                await writer.PatchComponentAsync<FilesReplacePrompt>(
                    DashboardResponses.Parameters(
                        (nameof(FilesReplacePrompt.Bucket), overwrite.Bucket),
                        (nameof(FilesReplacePrompt.Key), overwrite.Key),
                        (nameof(FilesReplacePrompt.SlotId), slotId)),
                    $"#{containerId} #{slotId}",
                    DatastarPatchMode.Replace,
                    ct);
                await DashboardResponses.PatchToastAsync(writer, DashboardTones.Warn, $"{overwrite.Key} already exists in {overwrite.Bucket}. Confirm replacement to overwrite.", "Object exists", ct);
            }),
        };
    }

    private static ValueTask CloseSlideOverAsync(DatastarWriter writer, string slideOverId, CancellationToken cancellationToken)
    {
        var id = DashboardJson.JsString(slideOverId);
        return writer.ExecuteScriptAsync(
            $"const d = document.getElementById({id}); if (d) {{ d.querySelector('form')?.reset(); const m = d.querySelector('[data-drop-meta]'); if (m) {{ m.removeAttribute('role'); m.removeAttribute('aria-live'); m.textContent = m.dataset.defaultMeta || ''; }} const s = d.querySelector('[data-replace-slot]'); if (s) {{ s.hidden = true; s.innerHTML = ''; }} if (d.open && typeof d.close === 'function') d.close(); }}",
            autoRemove: true,
            cancellationToken);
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
        FilesViewModel.DeleteBucketAsync(files, bucket, cancellationToken);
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
            new UploadObjectInput(bucket, form.Raw("key"), form.Raw(FilesRoutes.PrefixField), form.Raw(FilesRoutes.ReplaceField), upload),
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
