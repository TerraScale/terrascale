using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class TransactionTickets(ReplicationCoordinator coordinator) : IDisposable
{
    private sealed record Receipt(byte[] Body, string? Bookmark) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            if (Bookmark is not null)
            {
                httpContext.Response.Headers[ReplicationBookmarkMiddleware.BookmarkHeader] = Bookmark;
            }

            return Results.Bytes(Body, DirectJson.ContentType).ExecuteAsync(httpContext);
        }
    }

    internal static IResult Response(TransactionResponse response) =>
        new Receipt(JsonSerializer.SerializeToUtf8Bytes(response, ServerJson.Options), null);

    private sealed record Ticket(byte[] Payload, TransactionVersions Versions)
    {
        public TaskCompletionSource<IResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Started;
    }

    private readonly MemoryCache _tickets = new(new MemoryCacheOptions { SizeLimit = 64 * 1024 * 1024 });

    public void Dispose() => _tickets.Dispose();

    internal IResult Prepare(AuthorizedDatabase db, AuthenticatedApiKey key, TransactionRequest request, TransactionVersions versions)
    {
        var id = Guid.NewGuid();
        var scope = (db.EngineKey, db.Database.Id, key.KeyId, id);
        var ticket = new Ticket(JsonSerializer.SerializeToUtf8Bytes(request, ServerJson.Options), versions);
        _tickets.Set(scope, ticket, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30),
            Size = 2048L + ticket.Payload.Length + versions.Versions.Count * 256L,
        });
        return _tickets.TryGetValue(scope, out _)
            ? Results.Json(new { commitTicket = id }, ServerJson.Options)
            : RequestAuth.ErrorResult(503, "transaction_capacity", "Transaction reservation capacity reached.");
    }

    internal async ValueTask<IResult> CommitAsync(AuthorizedDatabase db, AuthenticatedApiKey key, Guid id,
        Func<TransactionRequest, TransactionVersions, ValueTask<IResult>> execute, CancellationToken cancellationToken)
    {
        var scope = (db.EngineKey, db.Database.Id, key.KeyId, id);
        var entry = _tickets.Get(scope);
        if (entry is Receipt receipt)
        {
            return receipt;
        }

        if (entry is not Ticket ticket)
        {
            return Unknown();
        }

        if (Interlocked.Exchange(ref ticket.Started, 1) != 0)
        {
            return await ticket.Completion.Task.WaitAsync(cancellationToken);
        }

        try
        {
            var commit = coordinator.BeginCommitScope();
            var result = await execute(JsonSerializer.Deserialize<TransactionRequest>(ticket.Payload, ServerJson.Options)!, ticket.Versions);
            if (result is Receipt written)
            {
                var completed = written with { Bookmark = commit.Resolve(db.EngineKey)?.Format() };
                _tickets.Set(scope, completed, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30),
                    Size = 2048L + completed.Body.Length,
                });
                ticket.Completion.SetResult(completed);
                return completed;
            }

            return result;
        }
        finally
        {
            ticket.Completion.TrySetResult(Unknown());
        }
    }

    private static IResult Unknown() =>
        RequestAuth.ErrorResult(409, "transaction_unknown", "The original transaction result is unavailable.");
}
