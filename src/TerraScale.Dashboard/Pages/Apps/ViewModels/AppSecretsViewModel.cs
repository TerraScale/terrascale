using System.Security.Cryptography;
using System.Text;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.ViewModels;

internal static class AppSecretsViewModel
{
    internal static ValueTask<AppSecretsViewModelData> LoadForSectionAsync(
        AppSectionContext context,
        CancellationToken cancellationToken) =>
        LoadCoreAsync(
            context.Client,
            context.ProjectId,
            context.App.Name,
            context.CanManage,
            context.Now,
            context.PageUrl,
            cancellationToken);

    internal static async ValueTask<AppSecretsViewModelData> LoadAsync(
        TerraScaleClient client,
        string projectId,
        ProjectInfo? initialProject,
        string appName,
        bool hostingEnabled,
        TimeProvider? time = null,
        string? pageUrl = null,
        CancellationToken cancellationToken = default)
    {
        var clock = time ?? TimeProvider.System;
        var now = clock.GetUtcNow();
        var resolvedPageUrl = pageUrl ?? DefaultPageUrl(projectId, appName);

        if (!hostingEnabled)
        {
            return new AppSecretsViewModelData(
                projectId,
                appName,
                resolvedPageUrl,
                now,
                false,
                [],
                Error: DashboardErrorMapper.Map(new ServiceUnavailable("hosting_disabled", "App hosting is disabled.", null)));
        }

        ProjectInfo? project;
        if (initialProject?.Id == projectId)
        {
            project = initialProject;
        }
        else
        {
            var projectOutcome = await client.Projects.GetProjectAsync(projectId, cancellationToken);
            if (projectOutcome is ApiFailure failure)
            {
                return new AppSecretsViewModelData(projectId, appName, resolvedPageUrl, now, false, [], Error: DashboardErrorMapper.Map(failure));
            }

            project = projectOutcome switch
            {
                ProjectInfo info => info,
                ApiFailure => null,
            };
        }

        if (project is null)
        {
            return new AppSecretsViewModelData(projectId, appName, resolvedPageUrl, now, false, []);
        }

        return await LoadCoreAsync(
            client,
            project.Id,
            appName,
            project.Role is ProjectRoles.Owner or ProjectRoles.Admin,
            now,
            resolvedPageUrl,
            cancellationToken);
    }

    private static async ValueTask<AppSecretsViewModelData> LoadCoreAsync(
        TerraScaleClient client,
        string projectId,
        string appName,
        bool canManage,
        DateTimeOffset now,
        string resolvedPageUrl,
        CancellationToken cancellationToken)
    {
        if (!canManage)
        {
            return new AppSecretsViewModelData(projectId, appName, resolvedPageUrl, now, false, []);
        }

        var secretsOutcome = await client.Apps.ListSecretsAsync(projectId, appName, cancellationToken);
        if (secretsOutcome is ApiFailure failure)
        {
            return new AppSecretsViewModelData(
                projectId,
                appName,
                resolvedPageUrl,
                now,
                true,
                [],
                Error: DashboardErrorMapper.Map(failure));
        }

        var preview = await client.Apps.ListSecretsAsync(projectId, appName, new AppSecretOptions(true), cancellationToken);
        if (preview is ApiFailure previewFailure)
        {
            return new AppSecretsViewModelData(projectId, appName, resolvedPageUrl, now, true, [],
                Error: DashboardErrorMapper.Map(previewFailure));
        }
        var items = UnwrapSecrets(secretsOutcome).Concat(UnwrapSecrets(preview).Where(item => item.Preview))
            .OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        var actors = await ResolveActorsAsync(client, projectId, items, cancellationToken);
        return new AppSecretsViewModelData(
            projectId,
            appName,
            resolvedPageUrl,
            now,
            true,
            items,
            actors);
    }

    private static IReadOnlyList<AppSecretMetadata> UnwrapSecrets(AppSecretListOutcome outcome) => outcome switch
    {
        AppSecretListResponse list => [.. list.Items.OrderBy(static s => s.Name, StringComparer.Ordinal)],
        ApiFailure => [],
    };

    private static async ValueTask<IReadOnlyDictionary<string, AppSecretActor>> ResolveActorsAsync(
        TerraScaleClient client,
        string projectId,
        AppSecretMetadata[] secrets,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, AppSecretActor>(StringComparer.Ordinal);
        if (secrets.Length == 0)
        {
            return map;
        }

        var needsMembers = secrets.Any(static s => s.UpdatedBy.StartsWith("user:", StringComparison.Ordinal));
        var needsKeys = secrets.Any(static s => s.UpdatedBy.StartsWith("key:", StringComparison.Ordinal));
        var membersTask = needsMembers ? client.Projects.ListMembersAsync(projectId, cancellationToken) : null;
        var keysTask = needsKeys ? client.Projects.ListApiKeysAsync(projectId, cancellationToken) : null;

        await Task.WhenAll(new Task?[] { membersTask, keysTask }.OfType<Task>());

        if (membersTask is not null)
        {
            foreach (var member in UnwrapMembers(await membersTask))
            {
                var display = string.IsNullOrWhiteSpace(member.Name) ? member.Email : member.Name;
                var tooltip = string.IsNullOrWhiteSpace(member.Email) || string.Equals(display, member.Email, StringComparison.OrdinalIgnoreCase)
                    ? $"{display} ({member.UserId})"
                    : $"{display} · {member.Email} ({member.UserId})";
                map[$"user:{member.UserId}"] = new AppSecretActor(display, tooltip);
            }
        }

        if (keysTask is not null)
        {
            foreach (var key in UnwrapKeys(await keysTask))
            {
                var display = string.IsNullOrWhiteSpace(key.Name) ? "API key" : $"API key {key.Name}";
                map[$"key:{key.Id}"] = new AppSecretActor(display, $"{display} ({key.Id})");
            }
        }

        return map;
    }

    private static IReadOnlyList<ProjectMemberInfo> UnwrapMembers(ListMembersOutcome outcome) => outcome switch
    {
        ProjectMembersResponse response => response.Members,
        ApiFailure => [],
    };

    private static IReadOnlyList<ApiKeyInfo> UnwrapKeys(ListApiKeysOutcome outcome) => outcome switch
    {
        IReadOnlyList<ApiKeyInfo> keys => keys,
        ApiFailure => [],
    };

    internal static async ValueTask<ConsoleCommandOutcome> SaveSecretAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        IFormFile? certificateFile,
        IFormFile? pemFile,
        CancellationToken cancellationToken)
    {
        var app = form["app"].Trim();
        var name = form["name"].Trim();
        var kind = form["kind"].Trim().ToLowerInvariant();
        var mode = form["mode"].Trim().ToLowerInvariant();
        var preview = form["preview"] == "true";
        var dialogId = mode == "replace"
            ? AppSecretsViewModelData.ReplaceDialogId(preview ? "preview-" + name : name)
            : AppSecretsViewModelData.AddDialogId;

        if (app.Length == 0)
        {
            return new ConsoleInvalid("Missing app", "Refresh Secrets and try again.");
        }

        if (!AppSecretsViewModelData.IsValidName(name))
        {
            return new ConsoleInvalid("Check the secret name", AppSecretsViewModelData.NameRule);
        }

        switch (kind)
        {
            case AppSecretsViewModelData.KindText:
            {
                var value = form.Raw("value");
                if (string.IsNullOrEmpty(value))
                {
                    return new ConsoleInvalid("Enter a secret value", "Provide a value before saving.");
                }

                if (Encoding.UTF8.GetByteCount(value) > AppSecretsViewModelData.MaxPlainBytes)
                {
                    return new ConsoleInvalid("Secret too large", "A secret value must be 64 KiB or smaller.");
                }

                var request = new PutAppSecretRequest(AppSecretsViewModelData.KindText, value);
                return await SaveRequestAsync(client, projectId, app, name, request, mode, dialogId, preview, cancellationToken);
            }
            case AppSecretsViewModelData.KindPkcs12:
            {
                if (certificateFile is null || certificateFile.Length == 0)
                {
                    return new ConsoleInvalid("Choose a certificate file", "Select a .p12 or .pfx certificate file to upload.");
                }

                if (certificateFile.Length > AppSecretsViewModelData.MaxPlainBytes)
                {
                    return new ConsoleInvalid("Certificate too large", "The certificate file must be 64 KiB or smaller.");
                }

                var rawPassword = form.Raw("password");
                string? password = rawPassword.Length == 0 ? null : rawPassword;
                if (password is not null && Encoding.UTF8.GetByteCount(password) > AppSecretsViewModelData.MaxPasswordBytes)
                {
                    return new ConsoleInvalid("Password too long", "The certificate password must be 1,024 bytes or shorter.");
                }

                var buffer = new byte[certificateFile.Length];
                try
                {
                    await using (var stream = certificateFile.OpenReadStream())
                    {
                        await stream.ReadExactlyAsync(buffer, cancellationToken);
                    }

                    var encoded = Convert.ToBase64String(buffer);
                    var request = new PutAppSecretRequest(AppSecretsViewModelData.KindPkcs12, encoded, password);
                    return await SaveRequestAsync(client, projectId, app, name, request, mode, dialogId, preview, cancellationToken);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(buffer);
                }
            }
            case AppSecretsViewModelData.KindPem:
            {
                string pemText;
                if (pemFile is { Length: > 0 })
                {
                    if (pemFile.Length > AppSecretsViewModelData.MaxPlainBytes)
                    {
                        return new ConsoleInvalid("PEM file too large", "The PEM file must be 64 KiB or smaller.");
                    }

                    var buffer = new byte[pemFile.Length];
                    try
                    {
                        await using (var stream = pemFile.OpenReadStream())
                        {
                            await stream.ReadExactlyAsync(buffer, cancellationToken);
                        }

                        pemText = Encoding.UTF8.GetString(buffer);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(buffer);
                    }
                }
                else
                {
                    pemText = form.Raw("pem");
                }

                if (string.IsNullOrWhiteSpace(pemText))
                {
                    return new ConsoleInvalid("Provide PEM content", "Paste a PEM certificate or unencrypted private key, or choose a .pem file.");
                }

                if (Encoding.UTF8.GetByteCount(pemText) > AppSecretsViewModelData.MaxPlainBytes)
                {
                    return new ConsoleInvalid("PEM too large", "The PEM content must be 64 KiB or smaller.");
                }

                var request = new PutAppSecretRequest(AppSecretsViewModelData.KindPem, pemText);
                return await SaveRequestAsync(client, projectId, app, name, request, mode, dialogId, preview, cancellationToken);
            }
            default:
                return new ConsoleInvalid("Choose a secret kind", "Pick text, certificate file (.p12 / .pfx), or PEM.");
        }
    }

    private static async ValueTask<ConsoleCommandOutcome> SaveRequestAsync(
        TerraScaleClient client,
        string projectId,
        string app,
        string name,
        PutAppSecretRequest request,
        string mode,
        string dialogId,
        bool preview,
        CancellationToken cancellationToken) =>
        await client.Apps.SetSecretAsync(projectId, app, name, request, new AppSecretOptions(preview), cancellationToken) switch
        {
            AppSecretMetadata saved => new ConsoleApplied(
                dialogId,
                DashboardTones.Ok,
                mode == "replace"
                    ? $"{saved.Name} was replaced with version {saved.Version}. The value is not shown again."
                    : $"{saved.Name} was saved as version {saved.Version}. The value is not shown again.",
                mode == "replace" ? "Secret replaced" : "Secret saved"),
            ApiFailure { Code: "invalid_request" } failure => new ConsoleInvalid(
                "Secret rejected",
                SafeSecretError(request.Kind, failure.Message)),
            ApiFailure { Code: "secret_limit" } => new ConsoleInvalid(
                "Secret limit reached",
                "This app already has 200 secrets. Delete an unused secret first."),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };

    internal static async ValueTask<ConsoleCommandOutcome> DeleteSecretAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var app = form["app"].Trim();
        var name = form["name"].Trim();
        if (app.Length == 0 || name.Length == 0)
        {
            return new ConsoleInvalid("Missing secret", "Refresh Secrets and choose a secret to delete.");
        }

        var typed = form[DashboardConfirm.NameField].Trim();
        if (!string.Equals(typed, name, StringComparison.Ordinal))
        {
            return new ConsoleInvalid(
                "Name does not match",
                typed.Length == 0
                    ? "Type the secret name to confirm deletion. Nothing was deleted."
                    : $"The name you typed does not match '{name}'. Nothing was deleted.");
        }

        return await client.Apps.DeleteSecretAsync(projectId, app, name, new AppSecretOptions(form["preview"] == "true"), cancellationToken) switch
        {
            AppSecretDeletedResponse deleted => new ConsoleApplied(
                null,
                DashboardTones.Ok,
                $"{deleted.Name} was deleted from {app}.",
                "Secret deleted"),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static string SafeSecretError(string kind, string? message)
    {
        if (kind == AppSecretsViewModelData.KindPkcs12)
        {
            return "Could not read the certificate file with that password. Check the file format and password and try again.";
        }

        if (kind == AppSecretsViewModelData.KindPem)
        {
            return "The PEM content must contain valid certificate or unencrypted private key blocks.";
        }

        return message is { Length: > 0 and <= 120 }
            && !message.Contains('\n', StringComparison.Ordinal)
            && !message.Contains('\r', StringComparison.Ordinal)
            && message.Contains("byte", StringComparison.OrdinalIgnoreCase)
            ? message
            : "Check the secret format and size, then try again.";
    }

    private static string DefaultPageUrl(string projectId, string appName) =>
        AppsRoutes.AppUrl(projectId, appName, AppSection.Secrets);
}
