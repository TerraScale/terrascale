using System.Formats.Tar;
using System.Text;
using TerraScale.Server.Features.Billing;
using ZstdSharp;

namespace TerraScale.Server.Features.Functions.Api;

public sealed class ListVersionsEndpoint(FunctionsAccess access, FunctionService functions, FunctionsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/functions/{function}/versions");
        Alias("/functions/{function}/versions");
        Document("List versions", "Lists the function's versions newest first with their state (preparing, ready or rejected), size, origin and the environments where each is active or a candidate. Requires functions:read for API keys.");
        Produces<WireList<VersionSummary>>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, false, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        var listed = await view.VersionsAsync(function, cancellationToken);
        if (listed is not IReadOnlyList<VersionSummary> versions)
        {
            return Problem(FunctionProblem.Of(listed));
        }

        var ordered = versions.OrderByDescending(static version => version.Number).ToList();
        var start = int.TryParse(Query("cursor"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var before)
            ? ordered.FindIndex(version => version.Number < before)
            : 0;
        var limit = Limit();
        var page = start < 0 ? [] : ordered.Skip(start).Take(limit).ToList();
        var next = start >= 0 && start + limit < ordered.Count ? page[^1].Number.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return Json(new WireList<VersionSummary>(page, next));
    }
}

public sealed class UploadVersionEndpoint(FunctionsAccess access, FunctionService functions, FunctionsView view, BillingStore billing, FunctionAbuseControl abuse) : FunctionsEndpoint(access)
{
    private static readonly SemaphoreSlim UploadSlots = new(2, 2);
    private static readonly TimeSpan SlotWait = TimeSpan.FromSeconds(2);

    public override void Configure()
    {
        Post("/projects/{projectId}/functions/{function}/versions");
        Alias("/functions/{function}/versions");
        Document("Upload a version", "Uploads a new version as multipart/form-data: the manifest part (manifest.json), the optional sources part (sources.tar.zst) and one part per build output named build/{name} with the X-TerraScale-Role header, plus an optional message. Answers 201 with the version in state preparing while its checks run, or rejected with diagnostics; poll the version until it is ready, then activate it. Function code counts toward the project's storage; a deploy that would pass the plan's storage answers 402 plan_limit_exceeded, and deleting old versions frees space. Requires Admin, or functions:deploy for API keys.");
        Produces<VersionDetail>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, false, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        if (!abuse.AllowUpload(caller.ProjectId, caller.OwnerId, caller.PlanSlug))
        {
            return Problem(new FunctionProblem(StatusCodes.Status429TooManyRequests, "functions_upload_rate_limited", "Too many function versions were uploaded for this project; retry shortly.", TimeSpan.FromSeconds(60)));
        }

        if (!await UploadSlots.WaitAsync(SlotWait, cancellationToken))
        {
            return Problem(new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "functions_busy", "Too many function versions are being uploaded on this server right now; retry shortly.", TimeSpan.FromSeconds(2)));
        }

        try
        {
            var language = FunctionNames.Language(function.Language) ?? TerraScale.Functions.Runtime.FunctionLanguage.JavaScript;
            var read = await VersionUpload.ReadAsync(HttpContext.Request, language, cancellationToken);
            if (read is not UploadForm form)
            {
                return read switch
                {
                    UploadRefused refused => Problem(new FunctionProblem(refused.Status, refused.Code, refused.Message)),
                    UploadForm => Problem(FunctionProblem.Invalid("The upload could not be read.")),
                };
            }

            var bytes = form.Manifest.Length + (form.Sources?.Bytes.Length ?? 0) + form.Parts.Sum(static part => (long)part.Bytes.Length);
            var reserved = await billing.ReserveStorageAsync(caller.OwnerId, caller.ProjectId, bytes, 0, cancellationToken);
            if (reserved is not StorageReservation reservation)
            {
                return reserved switch
                {
                    PlanLimitExceeded exceeded => Problem(FunctionProblem.PlanLimit(
                        $"This version needs {bytes} bytes of storage, and the project has used {exceeded.Used} of the {exceeded.Limit} bytes its {exceeded.PlanSlug} plan allows. Function code counts toward storage; deleting old versions frees space.")),
                    BillingStorageError => Problem(new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "quota_unavailable", "The project's storage could not be checked right now.", TimeSpan.FromSeconds(5))),
                    StorageReservation => Problem(FunctionProblem.Invalid("The upload could not be reserved.")),
                };
            }

            using (reservation)
            {
                return await functions.UploadAsync(function, caller, form, cancellationToken) switch
                {
                    VersionRecord version => await view.VersionAsync(function, version, cancellationToken) switch
                    {
                        VersionDetail detail => Json(detail, StatusCodes.Status201Created),
                        FunctionProblem problem => Problem(problem),
                    },
                    FunctionProblem problem => Problem(problem),
                };
            }
        }
        finally
        {
            _ = UploadSlots.Release();
        }
    }
}

public sealed class GetVersionEndpoint(FunctionsAccess access, FunctionService functions, FunctionsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/functions/{function}/versions/{version}");
        Alias("/functions/{function}/versions/{version}");
        Document("Get a version", "Answers one version by its id with its diagnostics, stored manifest, parts and build record. Requires functions:read for API keys.");
        Produces<VersionDetail>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, false, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        return await functions.VersionAsync(function, RouteValue("version"), cancellationToken) switch
        {
            VersionRecord version => await view.VersionAsync(function, version, cancellationToken) switch
            {
                VersionDetail detail => Json(detail),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class DeleteVersionEndpoint(FunctionsAccess access, FunctionService functions) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/functions/{function}/versions/{version}");
        Alias("/functions/{function}/versions/{version}");
        Document("Delete a version", "Deletes an inactive version and its stored code, freeing project storage. Refuses with 409 conflict while the version is active or a rollout candidate in any environment. Requires Admin, or functions:manage for API keys.");
        Produces(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, false, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        return await functions.DeleteVersionAsync(function, RouteValue("version"), cancellationToken) switch
        {
            VersionRecord deleted => Json(new { id = deleted.Id, number = deleted.Number, deleted = true }),
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class GetVersionSourceEndpoint(FunctionsAccess access, FunctionService functions) : FunctionsEndpoint(access)
{
    public const int MaxFiles = 2000;

    public const long MaxTextBytes = 32L * 1024 * 1024;

    public override void Configure()
    {
        Get("/projects/{projectId}/functions/{function}/versions/{version}/source");
        Alias("/functions/{function}/versions/{version}/source");
        Document("Get a version's sources", "Answers the version's sources.tar.zst as application/zstd, or with Accept: application/json the UTF-8 text files as { files: [{ path, text }] } for editing in the console. A version uploaded without sources answers 404. Requires functions:read for API keys.");
        Produces<SourceFiles>();
        Produces(StatusCodes.Status200OK);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, false, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        var version = await functions.VersionAsync(function, RouteValue("version"), cancellationToken);
        if (version is not VersionRecord record)
        {
            return Problem(FunctionProblem.Of(version));
        }

        var sources = await functions.SourcesAsync(record, cancellationToken);
        if (sources is not ReadOnlyMemory<byte> bytes)
        {
            return Problem(FunctionProblem.Of(sources));
        }

        if (!HttpContext.Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Bytes(bytes, "application/zstd", $"{function.Name}-v{record.Number}.tar.zst");
        }

        return await Files(bytes, cancellationToken) switch
        {
            SourceFiles files => Json(files),
            FunctionProblem problem => Problem(problem),
        };
    }

    private static async ValueTask<FunctionResult<SourceFiles>> Files(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        var files = new List<SourceFileEntry>();
        long total = 0;
        try
        {
            using var compressed = new MemoryStream(bytes.ToArray(), writable: false);
            await using var unpacked = new DecompressionStream(compressed);
            await using var reader = new TarReader(unpacked);
            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null)
                {
                    continue;
                }

                if (files.Count >= MaxFiles || entry.Length < 0 || total + entry.Length > MaxTextBytes)
                {
                    return FunctionProblem.Invalid($"The sources hold more than {MaxFiles} files or {MaxTextBytes} bytes; download them as sources.tar.zst instead.");
                }

                using var text = new MemoryStream();
                var chunk = new byte[16 * 1024];
                int read;
                while ((read = await entry.DataStream.ReadAsync(chunk, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > MaxTextBytes)
                    {
                        return FunctionProblem.Invalid($"The sources hold more than {MaxFiles} files or {MaxTextBytes} bytes; download them as sources.tar.zst instead.");
                    }

                    text.Write(chunk, 0, read);
                }

                files.Add(new SourceFileEntry(entry.Name.TrimStart('.', '/'), Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length)));
            }
        }
        catch (InvalidDataException)
        {
            return FunctionProblem.Invalid("The stored sources are not a readable tar.zst archive.");
        }
        catch (ZstdException)
        {
            return FunctionProblem.Invalid("The stored sources are not a readable tar.zst archive.");
        }

        return new SourceFiles(files);
    }
}
