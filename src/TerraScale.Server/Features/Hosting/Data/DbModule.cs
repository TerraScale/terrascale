using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed class DbModule(DbReads reads, DbWrites writes, DbTransactions transactions) : IAppHostModule
{
    public const string ModuleName = "ts_db";

    public string Name => ModuleName;

    public ValueTask<HostCallResult> CallAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Timeout());
        }

        return request.Op switch
        {
            "get" => reads.GetAsync(invocation, request, cancellationToken),
            "getMany" => reads.GetManyAsync(invocation, request, cancellationToken),
            "query" => reads.QueryAsync(invocation, request, cancellationToken),
            "aggregate" => reads.AggregateAsync(invocation, request, cancellationToken),
            "search" => reads.SearchAsync(invocation, request, cancellationToken),
            "vectorSearch" => reads.VectorSearchAsync(invocation, request, cancellationToken),
            "tenant" => reads.TenantAsync(invocation, request, cancellationToken),
            "insert" => writes.InsertAsync(invocation, request, cancellationToken),
            "update" => writes.UpdateAsync(invocation, request, cancellationToken),
            "upsert" => writes.UpsertAsync(invocation, request, cancellationToken),
            "delete" => writes.DeleteAsync(invocation, request, cancellationToken),
            "bulkInsert" => writes.BulkInsertAsync(invocation, request, cancellationToken),
            "bulkUpdate" => writes.BulkUpdateAsync(invocation, request, cancellationToken),
            "bulkDelete" => writes.BulkDeleteAsync(invocation, request, cancellationToken),
            "transaction" => transactions.ExecuteAsync(invocation, request, cancellationToken),
            _ => ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("Unsupported ts_db operation.")),
        };
    }
}
