using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Stacks;

public sealed class StackOperations(StackBridge bridge, RequestAuth auth, AuditStore audit, SystemStore systemStore)
{
    private readonly record struct BodyRejected(IResult Result);
    private readonly record struct EmptyBody;
    private readonly union RawBodyOutcome(byte[], EmptyBody, BodyRejected);
    private readonly union DeployBodyOutcome(DeployStackRequest, BodyRejected);
    private readonly union RollbackBodyOutcome(RollbackStackRequest, BodyRejected);

    internal async ValueTask<IResult> HandleAsync(HttpContext context, HttpMethod method, string? action, CancellationToken ct)
    {
        var access = await auth.AuthorizeProjectAsync(context, DatabaseAccess.RouteValue(context, "projectId"), ct);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await DispatchAsync(
                context,
                granted.Project.Id,
                context.Request.RouteValues["stack"]?.ToString(),
                method,
                null,
                action,
                ct),
        };
    }

    internal async ValueTask<IResult> HandleDeployAsync(HttpContext context, CancellationToken ct)
    {
        var access = await auth.AuthorizeProjectAsync(context, DatabaseAccess.RouteValue(context, "projectId"), ct);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await DeployAuthorizedAsync(context, granted.Project.Id, ct),
        };
    }

    internal async ValueTask<IResult> HandleRollbackAsync(HttpContext context, CancellationToken ct)
    {
        var access = await auth.AuthorizeProjectAsync(context, DatabaseAccess.RouteValue(context, "projectId"), ct);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await RollbackAuthorizedAsync(context, granted.Project.Id, ct),
        };
    }

    private async ValueTask<IResult> DeployAuthorizedAsync(HttpContext context, string projectId, CancellationToken ct)
    {
        if (context.Request.RouteValues["stack"]?.ToString() is not { } name || !StackRules.ValidName(name))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_stack", "Check the stack name.");
        }

        var body = await ReadDeployBodyAsync(context, ct);
        return body switch
        {
            DeployStackRequest request => await DispatchMutatingAsync(context, projectId, name, request, AuditActions.StackDeployed, ct),
            BodyRejected rejected => rejected.Result,
        };
    }

    private async ValueTask<IResult> RollbackAuthorizedAsync(HttpContext context, string projectId, CancellationToken ct)
    {
        if (context.Request.RouteValues["stack"]?.ToString() is not { } name || !StackRules.ValidName(name))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_stack", "Check the stack name.");
        }

        var body = await ReadRollbackBodyAsync(context, ct);
        return body switch
        {
            RollbackStackRequest request => await DispatchValidatedRollbackAsync(context, projectId, name, request, ct),
            BodyRejected rejected => rejected.Result,
        };
    }

    private ValueTask<IResult> DispatchValidatedRollbackAsync(
        HttpContext context,
        string projectId,
        string name,
        RollbackStackRequest request,
        CancellationToken ct)
    {
        if (StackBridge.ValidateRollback(request) is { } problem)
        {
            return ValueTask.FromResult(RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_stack", problem));
        }

        return DispatchMutatingAsync(context, projectId, name, request, AuditActions.StackRolledBack, ct);
    }

    private async ValueTask<IResult> DispatchMutatingAsync(
        HttpContext context,
        string projectId,
        string name,
        object body,
        string action,
        CancellationToken ct)
    {
        using var lifecycleGate = await systemStore.AcquireDatabaseLifecycleGateAsync(projectId, ct);
        var live = await systemStore.GetProjectUncachedAsync(projectId, ct);
        return live switch
        {
            ProjectInfo => await DispatchAsync(context, projectId, name, HttpMethod.Post, body, action, ct),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> DispatchAsync(
        HttpContext context, string projectId, string? name, HttpMethod method, object? body, string? action, CancellationToken ct)
    {
        var result = await bridge.SendAsync(projectId, name, method, body, ct);
        return result switch
        {
            StackInfo info when action is not null => await audit.RecordedAsync(context,
                Results.Json(info, HostingJson.Options), projectId, action, AuditTargets.Stack, info.Name),
            StackInfo info => Results.Json(info, HostingJson.Options),
            StackList list => Results.Json(list, HostingJson.Options),
            DeletedResponse deleted => await audit.RecordedAsync(context,
                Results.Json(deleted, HostingJson.Options), projectId, AuditActions.StackDeleted, AuditTargets.Stack, deleted.Id),
            HostingError error => RequestAuth.ErrorResult(error.Status, error.Code, error.Message),
        };
    }

    private static async ValueTask<DeployBodyOutcome> ReadDeployBodyAsync(HttpContext context, CancellationToken ct) =>
        await ReadRawBodyAsync(context, StackBridge.MaxDeployBodyBytes, allowEmpty: false, ct) switch
        {
            byte[] bytes => DeserializeDeploy(bytes),
            EmptyBody => new BodyRejected(InvalidJson("A JSON request body is required.")),
            BodyRejected rejected => rejected,
        };

    private static async ValueTask<RollbackBodyOutcome> ReadRollbackBodyAsync(HttpContext context, CancellationToken ct) =>
        await ReadRawBodyAsync(context, StackBridge.MaxRollbackBodyBytes, allowEmpty: true, ct) switch
        {
            byte[] bytes => DeserializeRollback(bytes),
            EmptyBody => new RollbackStackRequest(),
            BodyRejected rejected => rejected,
        };

    private static async ValueTask<RawBodyOutcome> ReadRawBodyAsync(HttpContext context, int maxBytes, bool allowEmpty, CancellationToken ct)
    {
        var request = context.Request;
        if (request.ContentLength is { } declared)
        {
            if (declared > maxBytes)
            {
                return new BodyRejected(PayloadTooLarge());
            }

            if (declared == 0)
            {
                return allowEmpty ? new EmptyBody() : new BodyRejected(InvalidJson("A JSON request body is required."));
            }

            if (!request.HasJsonContentType())
            {
                return new BodyRejected(UnsupportedMediaType("Expected a JSON request body."));
            }
        }
        else if (!string.IsNullOrEmpty(request.ContentType) && !request.HasJsonContentType())
        {
            return new BodyRejected(UnsupportedMediaType("Expected a JSON request body."));
        }

        var encoding = ResolveEncoding(request.ContentType);
        if (encoding is null)
        {
            return new BodyRejected(UnsupportedMediaType("The request charset is not supported."));
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature
            && (feature.MaxRequestBodySize is null || feature.MaxRequestBodySize > maxBytes))
        {
            feature.MaxRequestBodySize = maxBytes;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(maxBytes + 1);
        var total = 0;
        try
        {
            while (total <= maxBytes)
            {
                var read = await request.Body.ReadAsync(buffer.AsMemory(total, maxBytes + 1 - total), ct);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            if (total > maxBytes)
            {
                return new BodyRejected(PayloadTooLarge());
            }

            if (total == 0)
            {
                return allowEmpty ? new EmptyBody() : new BodyRejected(InvalidJson("A JSON request body is required."));
            }

            if (string.IsNullOrEmpty(request.ContentType))
            {
                return new BodyRejected(UnsupportedMediaType("Expected a JSON request body."));
            }

            if (encoding.CodePage == Encoding.UTF8.CodePage)
            {
                return buffer.AsSpan(0, total).ToArray();
            }

            return Encoding.Convert(encoding, Encoding.UTF8, buffer, 0, total);
        }
        catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return new BodyRejected(PayloadTooLarge());
        }
        catch (BadHttpRequestException)
        {
            return new BodyRejected(InvalidJson("The JSON request body is invalid."));
        }
        catch (DecoderFallbackException)
        {
            return new BodyRejected(InvalidJson("The request body is not valid for its declared charset."));
        }
        catch (ArgumentException) when (encoding.CodePage != Encoding.UTF8.CodePage)
        {
            return new BodyRejected(InvalidJson("The request body is not valid for its declared charset."));
        }
        finally
        {
            Array.Clear(buffer, 0, Math.Min(total, buffer.Length));
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static DeployBodyOutcome DeserializeDeploy(byte[] bytes)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<DeployStackRequest>(bytes, HostingJson.Options);
            return parsed is null ? new BodyRejected(InvalidJson("A JSON request body is required.")) : parsed;
        }
        catch (JsonException)
        {
            return new BodyRejected(InvalidJson("The JSON request body is invalid."));
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            return new BodyRejected(InvalidJson("The JSON request body is invalid."));
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    private static RollbackBodyOutcome DeserializeRollback(byte[] bytes)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<RollbackStackRequest>(bytes, HostingJson.Options);
            return parsed is null ? new BodyRejected(InvalidJson("A JSON request body is required.")) : parsed;
        }
        catch (JsonException)
        {
            return new BodyRejected(InvalidJson("The JSON request body is invalid."));
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            return new BodyRejected(InvalidJson("The JSON request body is invalid."));
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    private static Encoding? ResolveEncoding(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType)
            || !MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
            || !mediaType.Charset.HasValue)
        {
            return Encoding.UTF8;
        }

        try
        {
            return mediaType.Encoding;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static IResult InvalidJson(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", message);

    private static IResult PayloadTooLarge() =>
        RequestAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "The request body is larger than this endpoint accepts.");

    private static IResult UnsupportedMediaType(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", message);
}

public sealed class ListStacksEndpoint(StackOperations operations) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/stacks");
        AuthenticateInHandler();
        Tags("Compute");
        Summary("List stacks");
        Description("List project deployments with their status and reserved capacity. Requires read access.");
        Produces<StackList>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        operations.HandleAsync(HttpContext, HttpMethod.Get, null, cancellationToken);
}

public sealed class GetStackEndpoint(StackOperations operations) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/stacks/{stack}");
        AuthenticateInHandler();
        Tags("Compute");
        Summary("Get stack");
        Description("Show active and pending revisions, regional health and usage. Requires read access.");
        Produces<StackInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        operations.HandleAsync(HttpContext, HttpMethod.Get, null, cancellationToken);
}

public sealed class DeployStackEndpoint(StackOperations operations) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/stacks/{stack}/deploy");
        AuthenticateInHandler();
        Tags("Compute");
        Summary("Deploy stack");
        Description("Deploy a group of containers to dedicated project workers. Requires admin access.");
        Accepts<DeployStackRequest>("application/json");
        Produces<StackInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
        Produces<ApiError>(StatusCodes.Status415UnsupportedMediaType);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        operations.HandleDeployAsync(HttpContext, cancellationToken);
}

public sealed class RollbackStackEndpoint(StackOperations operations) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/stacks/{stack}/rollback");
        AuthenticateInHandler();
        Tags("Compute");
        Summary("Roll back stack");
        Description("Activate a previous complete stack revision. Requires admin access.");
        Accepts<RollbackStackRequest>("application/json");
        Produces<StackInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
        Produces<ApiError>(StatusCodes.Status415UnsupportedMediaType);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        operations.HandleRollbackAsync(HttpContext, cancellationToken);
}

public sealed class DeleteStackEndpoint(StackOperations operations) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/stacks/{stack}");
        AuthenticateInHandler();
        Tags("Compute");
        Summary("Delete stack");
        Description("Remove the deployment. Operator-managed volumes are retained. Requires admin access.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        operations.HandleAsync(HttpContext, HttpMethod.Delete, AuditActions.StackDeleted, cancellationToken);
}
