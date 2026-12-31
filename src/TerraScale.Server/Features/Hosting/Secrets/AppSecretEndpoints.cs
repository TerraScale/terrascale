using System.Security.Cryptography;
using System.Text;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Secrets;

internal static class AppSecretEndpointSupport
{
    internal const string CollectionRoute = "/projects/{projectId}/apps/{app}/secrets";
    internal const string PreviewRoute = "/projects/{projectId}/apps/{app}/preview-secrets";
    internal const string ItemRoute = CollectionRoute + "/{name}";
    internal const string AuditActionSet = "app_secret.set";
    internal const string AuditActionDeleted = "app_secret.deleted";
    internal const string AuditTarget = "app_secret";

    internal static async ValueTask<IResult> RunAsync(
        HttpContext context,
        RequestAuth auth,
        AppService? apps,
        AppSecretStore? secrets,
        Func<AppKey, AppSecretStore, ValueTask<IResult>> action,
        CancellationToken cancellationToken)
    {
        if (apps is null || secrets is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(context, "projectId");
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        if (access is not AuthorizedProjectAccess granted)
        {
            return access switch
            {
                AccessDenied denied => AppEndpointSupport.Denied(denied),
                AuthorizedProjectAccess => AppEndpointSupport.Error(HostingError.Storage()),
            };
        }

        var key = new AppKey(granted.Project.Id, DatabaseAccess.RouteValue(context, "app"));
        if (context.Request.Query.ContainsKey("preview"))
        {
            return AppEndpointSupport.Error(HostingError.Invalid("Use the preview-secrets route for preview values."));
        }
        var path = context.Request.Path.Value?.TrimEnd('/').Split('/') ?? [];
        var offset = context.Request.RouteValues.ContainsKey("name") ? 2 : 1;
        var preview = path.Length >= offset && path[^offset].Equals("preview-secrets", StringComparison.OrdinalIgnoreCase);
        if (preview && context.RequestServices.GetRequiredService<FleetKeyAccess>().CheckPreviewUpgrade(context) is { } blocked)
        {
            return blocked;
        }
        return await apps.GetAsync(key, cancellationToken) switch
        {
            HostedAppInfo => await action(preview ? key with { Preview = new AppPreviewScope("management", "preview") } : key, secrets),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }

    internal static async ValueTask<string> ActorAsync(HttpContext context, RequestAuth auth, CancellationToken cancellationToken) =>
        await auth.ResolveCallerAsync(context, cancellationToken) switch
        {
            AuthenticatedUser user => $"user:{user.UserId}",
            AuthenticatedApiKey apiKey => $"key:{apiKey.KeyId}",
            UnauthorizedCaller => "unknown",
        };

    internal static bool TryDecodeRequest(PutAppSecretRequest request, out AppSecretKind kind, out byte[] valueBytes, out string error)
    {
        valueBytes = [];
        error = string.Empty;
        if (!AppSecretKinds.TryParse(request.Kind, out kind))
        {
            error = "Secret kind must be text, pkcs12 or pem.";
            return false;
        }

        if (string.IsNullOrEmpty(request.Value))
        {
            error = "A secret needs a value.";
            return false;
        }

        switch (kind)
        {
            case AppSecretKind.Text or AppSecretKind.Pem:
            {
                if (request.Password is not null)
                {
                    error = "A password is only allowed for pkcs12 secrets.";
                    return false;
                }

                var maxBytes = Encoding.UTF8.GetMaxByteCount(request.Value.Length);
                if (maxBytes > AppSecretLimits.MaxPlainBytes && Encoding.UTF8.GetByteCount(request.Value) > AppSecretLimits.MaxPlainBytes)
                {
                    error = $"A secret value must be between 1 and {AppSecretLimits.MaxPlainBytes} bytes.";
                    return false;
                }

                valueBytes = Encoding.UTF8.GetBytes(request.Value);
                return true;
            }
            case AppSecretKind.Pkcs12:
            {
                var maxDecoded = (request.Value.Length / 4) * 3 + 3;
                if (maxDecoded > AppSecretLimits.MaxPlainBytes * 2)
                {
                    error = $"A pkcs12 secret envelope must be at most {AppSecretLimits.MaxPlainBytes} bytes.";
                    return false;
                }

                var buffer = new byte[maxDecoded];
                if (!Convert.TryFromBase64String(request.Value, buffer, out var written) || written == 0)
                {
                    CryptographicOperations.ZeroMemory(buffer);
                    error = "A pkcs12 secret value must be valid base64.";
                    return false;
                }

                if (written > AppSecretLimits.MaxPlainBytes)
                {
                    CryptographicOperations.ZeroMemory(buffer);
                    error = $"A pkcs12 secret envelope must be at most {AppSecretLimits.MaxPlainBytes} bytes.";
                    return false;
                }

                if (written == buffer.Length)
                {
                    valueBytes = buffer;
                }
                else
                {
                    valueBytes = buffer[..written];
                    CryptographicOperations.ZeroMemory(buffer);
                }

                return true;
            }
            default:
                error = "Secret kind must be text, pkcs12 or pem.";
                return false;
        }
    }
}

public sealed class ListAppSecretsEndpoint(RequestAuth auth, AppService? apps = null, AppSecretStore? secrets = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppSecretEndpointSupport.CollectionRoute).Alias(AppSecretEndpointSupport.PreviewRoute);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app secrets");
        Description("Lists secret metadata (name, kind, version, size, certificate expiry, update time and actor) for an app. Values are never returned. Requires Admin, or apps:secrets (or admin) for API keys.");
        Produces<AppSecretListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppSecretEndpointSupport.RunAsync(HttpContext, auth, apps, secrets, async (key, store) =>
            await store.ListAsync(key, cancellationToken) switch
            {
                AppSecretListResponse list => Results.Json(list, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class GetAppSecretEndpoint(RequestAuth auth, AppService? apps = null, AppSecretStore? secrets = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppSecretEndpointSupport.ItemRoute).Alias(AppSecretEndpointSupport.PreviewRoute + "/{name}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app secret metadata");
        Description("Returns metadata for one app secret (name, kind, version, size, certificate expiry, update time and actor). Secret values are never returned. Requires Admin, or apps:secrets (or admin) for API keys.");
        Produces<AppSecretMetadata>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppSecretEndpointSupport.RunAsync(HttpContext, auth, apps, secrets, async (key, store) =>
            await store.GetMetadataAsync(key, DatabaseAccess.RouteValue(HttpContext, "name"), cancellationToken) switch
            {
                AppSecretMetadata meta => Results.Json(meta, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class PutAppSecretEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null, AppSecretStore? secrets = null)
    : Endpoint<PutAppSecretRequest, IResult>
{
    public override void Configure()
    {
        Put(AppSecretEndpointSupport.ItemRoute).Alias(AppSecretEndpointSupport.PreviewRoute + "/{name}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Set an app secret");
        Description("Creates or rotates an encrypted secret (up to 64 KiB, at most 200 per app) with kind text, pkcs12 (base64 value plus optional password, verified on upload) or pem (validated as a certificate or unencrypted private key). Values are never returned or logged. Requires Admin, or apps:secrets (or admin) for API keys.");
        Produces<AppSecretMetadata>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(PutAppSecretRequest request, CancellationToken cancellationToken) =>
        AppSecretEndpointSupport.RunAsync(HttpContext, auth, apps, secrets, async (key, store) =>
        {
            var name = DatabaseAccess.RouteValue(HttpContext, "name");
            if (!AppSecretEndpointSupport.TryDecodeRequest(request, out var kind, out var valueBytes, out var error))
            {
                return AppEndpointSupport.Error(HostingError.Invalid(error));
            }

            try
            {
                var actor = await AppSecretEndpointSupport.ActorAsync(HttpContext, auth, cancellationToken);
                var result = await store.SetAsync(key, name, new AppSecretInput(kind, valueBytes, request.Password), actor, cancellationToken);
                return result switch
                {
                    AppSecretMetadata saved => await audit.RecordedAsync(
                        HttpContext,
                        Results.Json(saved, HostingJson.Options),
                        key.ProjectId,
                        AppSecretEndpointSupport.AuditActionSet,
                        AppSecretEndpointSupport.AuditTarget,
                        $"{key.Name}/{saved.Name}",
                        AuditStore.Details(
                            ("preview", saved.Preview.ToString()),
                            ("kind", saved.Kind),
                            ("version", saved.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            ("byte_length", saved.ByteLength.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            ("cert_not_after", saved.CertificateNotAfter?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)))),
                    HostingError failure => AppEndpointSupport.Error(failure),
                };
            }
            finally
            {
                CryptographicOperations.ZeroMemory(valueBytes);
            }
        }, cancellationToken);
}

public sealed class DeleteAppSecretEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null, AppSecretStore? secrets = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(AppSecretEndpointSupport.ItemRoute).Alias(AppSecretEndpointSupport.PreviewRoute + "/{name}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Delete an app secret");
        Description("Deletes a secret from the app and evicts its cached value from memory. Requires Admin, or apps:secrets (or admin) for API keys.");
        Produces<AppSecretDeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppSecretEndpointSupport.RunAsync(HttpContext, auth, apps, secrets, async (key, store) =>
        {
            var name = DatabaseAccess.RouteValue(HttpContext, "name");
            return await store.DeleteAsync(key, name, cancellationToken) switch
            {
                AppSecretDeletedResponse deleted => await audit.RecordedAsync(
                    HttpContext,
                    Results.Json(deleted, HostingJson.Options),
                    key.ProjectId,
                    AppSecretEndpointSupport.AuditActionDeleted,
                    AppSecretEndpointSupport.AuditTarget,
                    $"{key.Name}/{deleted.Name}",
                    AuditStore.Details(("name", deleted.Name), ("preview", (key.Preview is not null).ToString()))),
                HostingError error => AppEndpointSupport.Error(error),
            };
        }, cancellationToken);
}
