using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed record TransferCancelWish(string TransferId, string ProjectId, string FromUserId, string Via, DateTimeOffset At);

public sealed record TransferCancelSaved(bool Cancelled, string TransferId, string State, string Message);

public sealed partial class TransferCancelWishes
{
    public const string SavedState = "cancel_saved";
    public const string FileName = "transfer-cancel-wishes.json";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly TransferStore _store;
    private readonly CryptoService _crypto;
    private readonly TimeProvider _time;
    private readonly ILogger<TransferCancelWishes> _logger;
    private Dictionary<string, TransferCancelWish> _wishes;

    public TransferCancelWishes(ServerConfig config, TransferStore store, CryptoService crypto, TimeProvider time, ILogger<TransferCancelWishes> logger)
    {
        ArgumentNullException.ThrowIfNull(config);
        _path = Path.Combine(config.DataDirectory, FileName);
        _store = store;
        _crypto = crypto;
        _time = time;
        _logger = logger;
        _wishes = Load(_path);
    }

    public bool Has(string transferId)
    {
        lock (_gate)
        {
            return _wishes.ContainsKey(transferId);
        }
    }

    public IReadOnlyList<TransferCancelWish> List()
    {
        lock (_gate)
        {
            return [.. _wishes.Values];
        }
    }

    public void Remove(string transferId)
    {
        lock (_gate)
        {
            if (_wishes.Remove(transferId))
            {
                Save();
            }
        }
    }

    public async ValueTask<ProjectAuthorityReply?> SaveAsync(ProjectAuthorityCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var target = command.Kind == ProjectAuthorityKinds.CancelTransfer && command.TransferId is { Length: > 0 } id
            ? await ForSenderAsync(id, command.ActorUserId, cancellationToken)
            : command.Kind == ProjectAuthorityKinds.CancelByToken && ProjectCommands.Parse<TransferTokenPayload>(command) is { } payload
                ? await ForTokenAsync(payload.Token, cancellationToken)
                : null;
        if (target is not { } transfer)
        {
            return null;
        }

        var wish = new TransferCancelWish(transfer.Id, transfer.ProjectId, transfer.FromUserId,
            command.Kind == ProjectAuthorityKinds.CancelByToken ? "mail_link" : "console", _time.GetUtcNow());
        lock (_gate)
        {
            _wishes[transfer.Id] = wish;
            Save();
        }

        LogSaved(_logger, transfer.Id);
        return ProjectRouter.Ok(new TransferCancelSaved(false, transfer.Id, SavedState,
            "Your cancellation is saved. The server that decides project ownership is unreachable right now; the cancellation reaches it before any switch, and the project stays yours."),
            StatusCodes.Status202Accepted);
    }

    public static ProjectAuthorityCommand Command(TransferCancelWish wish, string authorityNode)
    {
        ArgumentNullException.ThrowIfNull(wish);
        return new ProjectAuthorityCommand(ProjectAuthorityKinds.CancelTransfer, authorityNode, wish.FromUserId, string.Empty, wish.ProjectId, wish.TransferId);
    }

    private async ValueTask<ProjectTransfer?> ForSenderAsync(string transferId, string actor, CancellationToken cancellationToken) =>
        await _store.GetAsync(transferId, cancellationToken) switch
        {
            ProjectTransfer { IsOpen: true, Kind: not TransferKinds.Admin } open when string.Equals(open.FromUserId, actor, StringComparison.Ordinal) => open,
            ProjectTransfer => null,
            TransferNotFound => null,
            SystemStorageError => null,
        };

    private async ValueTask<ProjectTransfer?> ForTokenAsync(string token, CancellationToken cancellationToken)
    {
        if (!token.StartsWith(TransferService.CancelTokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        return await _store.FindByTokenHashAsync("cancel_token_hash", _crypto.HashToken(token), cancellationToken) switch
        {
            ProjectTransfer { IsOpen: true, Kind: not TransferKinds.Admin } open => open,
            ProjectTransfer => null,
            TransferNotFound => null,
            SystemStorageError => null,
        };
    }

    private void Save()
    {
        var cutoff = _time.GetUtcNow() - Lifetime;
        _wishes = _wishes.Where(pair => pair.Value.At >= cutoff).ToDictionary(StringComparer.Ordinal);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(_wishes.Values.ToArray(), ServerJson.Options);
        if (WriteDurable(_path, bytes) is { } failure)
        {
            LogSaveFailed(_logger, failure);
        }
    }

    private static string? WriteDurable(string path, byte[] content)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            File.Delete(temp);
            return ex.Message;
        }
    }

    private static Dictionary<string, TransferCancelWish> Load(string path)
    {
        try
        {
            var wishes = File.Exists(path) ? JsonSerializer.Deserialize<TransferCancelWish[]>(File.ReadAllBytes(path), ServerJson.Options) : null;
            return (wishes ?? []).ToDictionary(wish => wish.TransferId, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Dictionary<string, TransferCancelWish>(StringComparer.Ordinal);
        }
    }

    [LoggerMessage(EventId = 8345, Level = LogLevel.Warning, Message = "Saved a cancellation of transfer {TransferId} while the project authority is unreachable")]
    private static partial void LogSaved(ILogger logger, string transferId);

    [LoggerMessage(EventId = 8346, Level = LogLevel.Error, Message = "Could not save transfer cancellations: {Reason}")]
    private static partial void LogSaveFailed(ILogger logger, string reason);
}
