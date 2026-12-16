using System.Globalization;
using System.Text;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.ContainerDeployments;

internal sealed class RegistryAuthentication(RequestDelegate next, RequestAuth auth, PlatformProductAccess products)
{
    internal static readonly object Route = new();

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!request.Path.StartsWithSegments("/v2", StringComparison.Ordinal))
        {
            await next(context);
            return;
        }

        var response = context.Response;
        ReadCacheHeaders.ApplyNoStore(response);
        response.Headers["Docker-Distribution-Api-Version"] = "registry/2.0";
        response.Headers.XContentTypeOptions = "nosniff";
        var parts = request.Path.Value!.TrimEnd('/').Split('/');
        var ping = parts is ["", "v2"];
        if (!ping && !(parts is ["", "v2", "ts", var id, var service, _, _, ..]
            && ImageRepository.ValidProject(id) && ContainerAllowlist.IsServiceName(service)))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (request.Headers.Cookie.Count != 0 || request.Headers.Authorization.Count != 1 || !Normalize(context))
        {
            await Challenge(context);
            return;
        }

        if (ping)
        {
            if (await auth.ResolveCallerAsync(context, context.RequestAborted) is not AuthenticatedUser user)
            {
                await Challenge(context);
                return;
            }

            var failure = await DenialAsync(products, user.UserId, context.RequestAborted);
            await (failure ?? Results.Json(new { }, ServerJson.Options)).ExecuteAsync(context);
            return;
        }

        context.Items[Route] = parts;
        await next(context);
    }

    internal static async ValueTask<IResult?> DenialAsync(PlatformProductAccess products, string userId, CancellationToken cancellationToken) =>
        await products.CheckAsync(userId, PlatformFeatures.Registry, cancellationToken) switch
        {
            PlatformFeatureEnabled => null,
            PlatformFeatureDisabled => new RegistryFailure(403, "DENIED", "This feature is currently disabled.").Result(),
            SystemStorageError => new RegistryFailure(503, "UNAVAILABLE", "Feature availability could not be checked.").Result(),
        };

    private static bool Normalize(HttpContext context)
    {
        if (RequestAuth.TryExtractBearerTokenSpan(context, out var token))
        {
            return !token.IsEmpty;
        }

        var header = context.Request.Headers.Authorization.ToString();
        if (header.Length > 4096 || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Span<byte> buffer = stackalloc byte[3072];
        if (!Convert.TryFromBase64Chars(header.AsSpan(6), buffer, out var count))
        {
            return false;
        }

        var pair = buffer[..count];
        ReadOnlySpan<byte> prefix = "terrascale:"u8;
        if (!pair.StartsWith(prefix) || pair.Length <= prefix.Length || pair[prefix.Length..].ContainsAnyExceptInRange((byte)33, (byte)126))
        {
            return false;
        }

        context.Request.Headers.Authorization = "Bearer " + Encoding.ASCII.GetString(pair[prefix.Length..]);
        return true;
    }

    private static Task Challenge(HttpContext context)
    {
        context.Response.Headers.WWWAuthenticate = "Basic realm=\"TerraScale Registry\"";
        return new RegistryFailure(401, "UNAUTHORIZED", "Sign in with a project owner session.").Result().ExecuteAsync(context);
    }
}

internal sealed class RegistryMiddleware(RequestDelegate next, RequestAuth auth, SystemStore store, TimeProvider time, PlatformProductAccess products)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Items[RegistryAuthentication.Route] is not string[] parts)
        {
            await next(context);
            return;
        }

        var project = parts[3].ToUpperInvariant();
        var result = await OwnerSessionAccess.AuthorizeAsync(auth, store, context, project, context.RequestAborted) switch
        {
            AccessDenied denied => new RegistryFailure(denied.StatusCode, "DENIED", denied.Error.Message).Result(),
            OwnerSessionGranted granted => await RegistryAuthentication.DenialAsync(products, granted.User.UserId, context.RequestAborted)
                ?? await ServeAsync(context, project, parts),
        };
        await result.ExecuteAsync(context);
    }

    private async ValueTask<IResult> ServeAsync(HttpContext context, string project, string[] parts)
    {
        var services = context.RequestServices.GetService<ContainerReleases>();
        if (services is null)
        {
            return ContainerEndpointSupport.Error(ContainerError.Disabled());
        }

        return services.Resolve(project, parts[4]) switch
        {
            AllowedContainer entry when services.Registry?.Open(entry) is { } repo =>
                await DispatchAsync(context, parts, repo, time.GetUtcNow()),
            AllowedContainer => new RegistryFailure(404, "NAME_UNKNOWN", "Registry repository not configured.").Result(),
            ContainerError error => ContainerEndpointSupport.Error(error),
        };
    }

    private static async ValueTask<IResult> DispatchAsync(HttpContext context, string[] parts, ImageRepository repo, DateTimeOffset now)
    {
        var request = context.Request;
        var method = request.Method;
        var response = context.Response;
        var ct = context.RequestAborted;
        var name = $"ts/{parts[3]}/{parts[4]}";
        var prefix = "/v2/" + name;
        if (parts is [.., "tags", "list"] && parts.Length == 7 && method == "GET")
        {
            return Results.Json(new { name, tags = repo.Summary(now).Tags.Select(t => t.Tag) }, ServerJson.Options);
        }

        if (parts.Length == 7 && parts[5] is "manifests" or "blobs" && method is "GET" or "HEAD")
        {
            return repo.Read(parts[6], parts[5] == "manifests", response);
        }

        if (parts.Length == 7 && parts[5] == "manifests" && method == "PUT")
        {
            using var bytes = new MemoryStream();
            await request.Body.CopyToAsync(bytes, ct);
            return repo.Publish(parts[6], bytes.ToArray(), request.ContentType, now) switch
            {
                PublishedImage published => Created(response, prefix + "/manifests/", published.Digest),
                RegistryFailure failure => failure.Result(),
            };
        }

        if (parts[5] != "blobs" || parts[6] != "uploads" || parts.Length > 8)
        {
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }

        var location = prefix + "/blobs/uploads/";
        if (parts.Length == 7 && method == "POST")
        {
            return repo.Start(now) is { } upload ? Progress(response, location, upload, 0, 202) : RegistryFailure.Full.Result();
        }

        if (parts.Length != 8 || !Guid.TryParseExact(parts[7], "N", out _))
        {
            return RegistryFailure.UnknownUpload.Result();
        }

        var id = parts[7];
        if (method is "GET" or "DELETE")
        {
            return repo.Offset(id, method == "DELETE", now) is { } length
                ? Progress(response, location, id, length, 204)
                : RegistryFailure.UnknownUpload.Result();
        }

        if (method is not ("PUT" or "PATCH"))
        {
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }

        var digest = method == "PUT" ? request.Query["digest"].ToString() : null;
        if (digest is not null && !ImageRepository.IsDigest(digest))
        {
            return RegistryFailure.Digest.Result();
        }

        return await repo.AppendAsync(id, request, digest, now, ct) switch
        {
            Uploaded when digest is not null => Created(response, prefix + "/blobs/", digest),
            Uploaded chunk => Progress(response, location, id, chunk.Length, 202),
            WrongOffset conflict => Progress(response, location, id, conflict.Offset, 416),
            RegistryFailure failure => failure.Result(),
        };
    }

    private static IResult Progress(HttpResponse response, string location, string id, long size, int status)
    {
        response.Headers.Location = location + id;
        response.Headers["Docker-Upload-UUID"] = id;
        response.Headers["Range"] = "0-" + Math.Max(0, size - 1).ToString(CultureInfo.InvariantCulture);
        return Results.StatusCode(status);
    }

    private static IResult Created(HttpResponse response, string prefix, string digest)
    {
        response.Headers.Location = prefix + digest;
        response.Headers["Docker-Content-Digest"] = digest;
        return Results.StatusCode(StatusCodes.Status201Created);
    }
}
