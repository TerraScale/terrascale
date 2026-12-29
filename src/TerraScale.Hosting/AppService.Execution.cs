using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Hosting;

public sealed record AppExecution(AppReply Reply, string Version, string StateId, string DatabaseKey, AppFileBody? File = null)
{
    public AppReadSet? Reads { get; init; }
}
public readonly union AppExecutionResult(AppExecution, HostingError);

public sealed partial class AppService
{
    private sealed record ApplicationOutput(
        AppReply Reply, AppSnapshot Snapshot, string Partition, AppReadSet Reads, string UserId, string InvocationId, bool IsPayment, bool BypassQuota);
    private readonly union OutputResult(ApplicationOutput, HostingError);

    public async ValueTask<AppExecutionResult> ExecuteAsync(
        AppKey key, AppRequest request, string? expectedVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        var started = logs.Start();
        using var lease = request.Method == "POST" ? await gates.AcquireAsync(key.Id, ct) : null;
        return await catalog.GetAsync(key, ct) switch
        {
            AppRecord record => Logged(key, request, record.Version, started, await RunReleaseAsync(key, record, request, expectedVersion, ct)),
            HostingError error => error,
        };
    }

    private AppExecutionResult Logged(AppKey key, AppRequest request, string version, long started, AppExecutionResult result)
    {
        logs.Record(key, request, version, started, result);
        return result;
    }

    private async ValueTask<AppExecutionResult> RunReleaseAsync(
        AppKey key, AppRecord record, AppRequest request, string? expectedVersion, CancellationToken ct)
    {
        if (expectedVersion is not null && expectedVersion != record.Version)
        {
            return HostingError.Conflict();
        }

        if (request.Message is { } message && !AppQueues.Consumes(record.Releases[0], message.Queue)) { return QueueUnbound; }
        return await EvaluateAsync(key, record.Version, request, null, record.Releases[0].Database, ct) switch
        {
            ApplicationOutput output when request.Payment is not null
                && output.Reply is not { Status: 200, Format: "text", Body: "accepted" } =>
                new HostingError(409, "payment_pending", "The application must confirm this receipt."),
            ApplicationOutput { Reply.Body: null } when request.IsAdmin =>
                HostingError.Invalid("An invoked function must return text or JSON."),
            ApplicationOutput { Reply.Writes: not null } output when !IsBatch(output.Reply, request.Method) => HostingError.Failed(),
            ApplicationOutput output => AppValidation.Validate(output.Reply, request.Method) switch
            {
                HostingSuccess => await CommitAsync(record, output, ct),
                HostingError => HostingError.Failed(),
            },
            HostingError error => error,
        };
    }


    public async ValueTask<HostingResult> DeliverAsync(
        AppKey key, AppDatabase database, string queue, Func<CancellationToken, ValueTask<AppQueueMessage?>> claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(claim);
        using var lease = await gates.AcquireAsync(key.Id, ct);
        return await catalog.GetAsync(key, ct) switch
        {
            AppRecord record when record.Releases[0].Database == database && AppQueues.Consumes(record.Releases[0], queue) =>
                await DeliverToReleaseAsync(record, queue, claim, ct),
            AppRecord => QueueUnbound,
            HostingError error => error,
        };
    }

    private async ValueTask<HostingResult> DeliverToReleaseAsync(
        AppRecord record, string queue, Func<CancellationToken, ValueTask<AppQueueMessage?>> claim, CancellationToken ct)
    {
        if (await claim(ct) is not { } message) { return new HostingSuccess(); }
        if (message.Queue != queue) { return QueueUnbound; }
        var request = new AppRequest("POST", AppQueues.PathPrefix + queue, "", NoFields, NoFields, "", Message: message);
        var started = logs.Start();
        return Logged(record.Key, request, record.Version, started, await RunReleaseAsync(record.Key, record, request, record.Version, ct)) switch
        {
            AppExecution { Reply.Status: < 400 } => new HostingSuccess(),
            AppExecution execution => new HostingError(execution.Reply.Status, "queue_message_rejected", "The app did not accept the queue message."),
            HostingError failure => failure,
        };
    }

    private static readonly HostingError QueueUnbound =
        new(409, "queue_binding_changed", "The active release no longer consumes this queue.");

    private async ValueTask<OutputResult> EvaluateAsync(
        AppKey key, string version, AppRequest request, byte[]? candidate, AppDatabase? database, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var input = request with
        {
            UnixTime = now.ToUnixTimeSeconds(),
            UnixTimeMs = now.ToUnixTimeMilliseconds(),
            InvocationId = request.Method == "POST"
                ? request.Payment is { } payment ? PaymentInvocationId(payment) : Guid.NewGuid().ToString("N")
                : "",
            Partition = "",
            Shared = null,
            HasDatabase = AppPersonalDatabase.IsAvailable(database, request.UserId),
            Documents = null,
            Results = null,
            Uploads = null,
            PaymentMode = merchants.Primary(key)?.Mode ?? "",
        };
        return await states.ReadAsync(key, ct) switch
        {
            AppSnapshot snapshot => await RunAsync(key, version, input, candidate, snapshot, database, AppReadSet.None, ct),
            HostingError error => error,
        };
    }

    private async ValueTask<OutputResult> RunAsync(AppKey key, string version, AppRequest input,
        byte[]? candidate, AppSnapshot snapshot, AppDatabase? database, AppReadSet reads, CancellationToken ct)
    {
        var result = await runtime.InvokeAsync(key, version, input with { State = snapshot.State }, candidate, ct);
        return result switch
        {
            AppReply { Partition: null, Query: null, Queries: null, ListUploads: null } reply =>
                new ApplicationOutput(reply, snapshot, input.Partition, reads, input.UserId, input.InvocationId,
                    input.Payment is not null, input.Payment is { Mode: "stripe" }),
            AppReply { Partition: null, Query: null, Queries: null, ListUploads: { } folder, Status: 200, Body: null, Page: null, Write: null,
                Writes: null, State: null, Format: null, Attachment: var file, SaveFile: null, Filename: null }
                when input.Uploads is null && input.Documents is null && input.Results is null && AppValidation.IsField(folder) && AppFiles.IsId(input.UserId)
                    && (file is null || !file.Play && file.Folder == folder && AppFiles.IsId(file.Owner) && AppFiles.IsId(file.Id)) =>
                await files.ListAsync(new AppFileScope(key, file?.Owner ?? input.UserId, AppFiles.UploadPrefix + folder), ct) switch
                {
                    AppFileList list => await RunAsync(key, version, input with
                    {
                        Uploads = file is null ? list : new AppFileList(list.Items.Where(item => item.Id == file.Id).ToArray())
                    }, candidate, snapshot, database, reads, ct),
                    HostingError error => error,
                },
            AppReply { Query: { } query, Queries: null, Partition: null, ListUploads: null, Filename: null, Attachment: null, SaveFile: null, Write: null, Writes: null, Body: null, State: null, Page: null, Format: null, Status: 200 }
                when input.Documents is null && input.Results is null && input.Uploads is null => await documents.ReadAsync(key, database, input.UserId, query, ct) switch
                {
                    AppRead read => await RunAsync(key, version, input with { Documents = read.Documents },
                        candidate, snapshot, database, AppReadSet.From(read.DatabaseKey, [query]), ct),
                    HostingError error => error,
                },
            AppReply { Queries: { } queries, Query: null, Partition: null, ListUploads: null, Filename: null, Attachment: null, SaveFile: null, Write: null, Writes: null, Body: null, State: null, Page: null, Format: null, Status: 200 }
                when input.Documents is null && input.Results is null && input.Uploads is null => await documents.ReadManyAsync(key, database, input.UserId, queries, ct) switch
                {
                    AppReads many => await RunAsync(key, version, input with { Results = many.Results },
                        candidate, snapshot, database, AppReadSet.From(many.DatabaseKey, queries), ct),
                    HostingError error => error,
                },
            AppReply { Partition: { Length: > 0 and <= 96 } partition, ListUploads: null, Filename: null, Attachment: null, SaveFile: null, Write: null, Writes: null, Query: null, Queries: null, Body: null, State: null, Page: null, Format: null, Status: 200 }
                when input.Documents is null && input.Results is null && input.Uploads is null && input.Partition.Length == 0 && partition.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') =>
                await states.ReadAsync(key, partition, ct) switch
                {
                    AppSnapshot data => await RunAsync(key, version, input with
                    {
                        Partition = partition,
                        Shared = snapshot.State,
                    }, candidate, data, database, reads, ct),
                    HostingError error => error,
                },
            AppReply => HostingError.Failed(),
            HostingError error => error,
        };
    }

    private static string PaymentInvocationId(AppPayment payment)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes($"payment:{payment.Receipt}"), hash);
        return Convert.ToHexStringLower(hash[..16]);
    }

    private static bool IsBatch(AppReply reply, string method) =>
        method == "POST" && reply is { Status: < 400, Write: null, State: null, SaveFile: null, Attachment: null, Writes.Count: > 0 and <= AppDocumentStore.MaxWrites };

    private async ValueTask<AppExecutionResult> CommitAsync(
        AppRecord record, ApplicationOutput output, CancellationToken ct)
    {
        var (reply, snapshot, partition, reads, userId, invocationId, isPayment, bypassQuota) = output;
        var execution = new AppExecution(reply with { State = null, Write = null, Writes = null, SaveFile = null }, record.Version,
            AppStateStore.StateId(record.Key, partition), reads.DatabaseKey) { Reads = reads };
        if (reply.SaveFile is { } save)
        {
            if (!AppFiles.IsId(userId) || !AppFiles.IsId(invocationId))
            {
                return new HostingError(401, "sign_in_required", "Sign in to save an export.");
            }
            var scope = new AppFileScope(record.Key, userId, save.Folder);
            if (isPayment)
            {
                switch (await files.ListAsync(scope, ct))
                {
                    case AppFileList list when list.Items.Any(item => item.Id == invocationId):
                        return execution;
                    case AppFileList:
                        break;
                    case HostingError error:
                        return error;
                }
            }
            return await AddFileAsync(scope, invocationId, save.Name, Encoding.UTF8.GetBytes(save.Contents), bypassQuota, ct) switch
            {
                HostingSuccess => execution,
                HostingError error => error,
            };
        }
        if (reply.Attachment is { } file)
        {
            var scope = new AppFileScope(record.Key, file.Owner, AppFiles.UploadPrefix + file.Folder);
            return await files.ReadAsync(scope, file.Id, ct) switch
            {
                AppFileBody data when !file.Play || AppFiles.MediaType(data.Name) is not null => execution with { File = data },
                AppFileBody => HostingError.Invalid("Use a supported media file."),
                HostingError error => error,
            };
        }
        if (reply.Writes is { } writes)
        {
            return await documents.WriteManyAsync(record.Key, record.Releases[0].Database, userId, writes, bypassQuota, ct) switch
            {
                HostingSuccess => execution,
                HostingError error => error,
            };
        }
        if (reply.Write is { } write)
        {
            return await documents.WriteAsync(record.Key, record.Releases[0].Database, userId, write, bypassQuota, ct) switch
            {
                HostingSuccess => execution,
                HostingError error => error,
            };
        }
        if (reply.State is null)
        {
            return execution;
        }

        var written = bypassQuota
            ? await states.WriteAsync(record.Key, partition, reply.State, snapshot.UpdatedAt, ct)
            : await quota.WriteAsync(record.Key, AppQuota.Growth(snapshot, reply.State),
                token => states.WriteAsync(record.Key, partition, reply.State, snapshot.UpdatedAt, token), ct);
        return written switch
        {
            HostingSuccess => execution,
            HostingError error => error,
        };
    }
}
