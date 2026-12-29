using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed partial class DbReads(AppDataAccess access)
{
    public const int MaxGetManyIds = 500;

    public ValueTask<HostCallResult> GetAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (CheckPayloadSize(request, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        if (!AppDataAccess.TryReadCollection(request.Meta, out var collection, out var collectionError))
        {
            return ValueTask.FromResult<HostCallResult>(collectionError!);
        }

        if (!AppDataAccess.TryReadDocumentId(request.Meta, out var id, out var idError))
        {
            return ValueTask.FromResult<HostCallResult>(idError!);
        }

        return ParseReadOptions(request.Meta) switch
        {
            HostFailure optionsFailure => ValueTask.FromResult<HostCallResult>(optionsFailure),
            DocumentReadOptions readOptions => access.ExecuteReadAsync(
                invocation,
                new AppDataReadOptions(bindingName, EndpointGroups.Documents, bytesIn, collection),
                async (ctx, ct) => await ctx.Scoped.GetAsync(collection, id, readOptions, ct).ConfigureAwait(false) switch
                {
                    StoredDocument doc => AppDataReadResult.Ok(AppDataAccess.ToJsonElement<StoredDocument>(doc, out var bytesOut), 1, bytesOut),
                    DocumentNotFound => AppDataReadResult.Ok(AppDataAccess.NullJsonElement(), 0, 4),
                    CollectionNotFound missing => AppDataReadResult.CollectionMissing(missing.Name),
                    HostFailure failure => AppDataReadResult.Failed(failure),
                },
                cancellationToken),
        };
    }

    public ValueTask<HostCallResult> GetManyAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (CheckPayloadSize(request, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        if (!AppDataAccess.TryReadCollection(request.Meta, out var collection, out var collectionError))
        {
            return ValueTask.FromResult<HostCallResult>(collectionError!);
        }

        return ParseIds(request.Meta) switch
        {
            HostFailure idsFailure => ValueTask.FromResult<HostCallResult>(idsFailure),
            IReadOnlyList<string> ids => ParseReadOptions(request.Meta) switch
            {
                HostFailure optionsFailure => ValueTask.FromResult<HostCallResult>(optionsFailure),
                DocumentReadOptions readOptions => access.ExecuteReadAsync(
                    invocation,
                    new AppDataReadOptions(bindingName, EndpointGroups.Documents, bytesIn, collection),
                    (ctx, ct) => ExecuteGetManyAsync(ctx, collection, ids, readOptions, ct),
                    cancellationToken),
            },
        };
    }

    private static async ValueTask<AppDataReadResult> ExecuteGetManyAsync(
        AppDataReadContext ctx,
        string collection,
        IReadOnlyList<string> ids,
        DocumentReadOptions readOptions,
        CancellationToken ct)
    {
        var distinct = ids.Count == 0 ? (IReadOnlyList<string>)Array.Empty<string>() : DeduplicateIds(ids);
        return await ctx.Scoped.GetManyAsync(collection, distinct, readOptions, ct).ConfigureAwait(false) switch
        {
            QueryResponse page => ids.Count == 0
                ? AppDataReadResult.Ok(AppDataAccess.ToJsonElement(Array.Empty<StoredDocument?>(), out var emptyBytes), 0, emptyBytes)
                : BuildOrderedGetMany(ids, page.Items),
            CollectionNotFound missing => AppDataReadResult.CollectionMissing(missing.Name),
            HostFailure failure => AppDataReadResult.Failed(failure),
        };
    }

    public ValueTask<HostCallResult> QueryAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (CheckPayloadSize(request, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        if (!AppDataAccess.TryReadCollection(request.Meta, out var collection, out var collectionError))
        {
            return ValueTask.FromResult<HostCallResult>(collectionError!);
        }

        return DeserializeBody<QueryRequest>(request.Meta) switch
        {
            HostFailure parseFailure => ValueTask.FromResult<HostCallResult>(parseFailure),
            QueryRequest queryRequest => ExecuteQueryAsync(invocation, request.Meta, bindingName, collection, bytesIn, queryRequest, cancellationToken),
        };
    }

    private ValueTask<HostCallResult> ExecuteQueryAsync(
        AppInvocation invocation,
        JsonElement meta,
        string? bindingName,
        string collection,
        long bytesIn,
        QueryRequest queryRequest,
        CancellationToken cancellationToken)
    {
        if (ApplyTotalAlias(meta, queryRequest.IncludeTotal, out var includeTotal) is { } totalError)
        {
            return ValueTask.FromResult<HostCallResult>(totalError);
        }

        if (includeTotal != queryRequest.IncludeTotal)
        {
            queryRequest = queryRequest with { IncludeTotal = includeTotal };
        }

        return access.ExecuteReadAsync(
            invocation,
            new AppDataReadOptions(bindingName, EndpointGroups.Queries, bytesIn, collection),
            async (ctx, ct) => await ctx.Scoped.QueryAsync(collection, queryRequest, ct).ConfigureAwait(false) switch
            {
                QueryResponse page => AppDataReadResult.Ok(SerializeQueryPage(page, out var bytesOut), page.Items.Count, bytesOut),
                CollectionNotFound missing => AppDataReadResult.CollectionMissing(missing.Name),
                HostFailure failure => AppDataReadResult.Failed(failure),
            },
            cancellationToken);
    }

    public ValueTask<HostCallResult> AggregateAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (CheckPayloadSize(request, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        if (!AppDataAccess.TryReadCollection(request.Meta, out var collection, out var collectionError))
        {
            return ValueTask.FromResult<HostCallResult>(collectionError!);
        }

        return DeserializeBody<AggregateRequest>(request.Meta) switch
        {
            HostFailure parseFailure => ValueTask.FromResult<HostCallResult>(parseFailure),
            AggregateRequest aggregateRequest => access.ExecuteReadAsync(
                invocation,
                new AppDataReadOptions(bindingName, EndpointGroups.Aggregate, bytesIn, collection),
                async (ctx, ct) => await ctx.Scoped.AggregateAsync(collection, aggregateRequest, ct).ConfigureAwait(false) switch
                {
                    AggregateResponse resp => AppDataReadResult.Ok(AppDataAccess.ToJsonElement(resp, out var bytesOut), Math.Max(1, resp.Rows.Count), bytesOut),
                    CollectionNotFound missing => AppDataReadResult.CollectionMissing(missing.Name),
                    HostFailure failure => AppDataReadResult.Failed(failure),
                },
                cancellationToken),
        };
    }

    public ValueTask<HostCallResult> SearchAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (CheckPayloadSize(request, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        if (!AppDataAccess.TryReadCollection(request.Meta, out var collection, out var collectionError))
        {
            return ValueTask.FromResult<HostCallResult>(collectionError!);
        }

        return DeserializeBody<SearchRequest>(request.Meta) switch
        {
            HostFailure parseFailure => ValueTask.FromResult<HostCallResult>(parseFailure),
            SearchRequest searchRequest => ExecuteSearchAsync(invocation, request.Meta, bindingName, collection, bytesIn, searchRequest, cancellationToken),
        };
    }

    private ValueTask<HostCallResult> ExecuteSearchAsync(
        AppInvocation invocation,
        JsonElement meta,
        string? bindingName,
        string collection,
        long bytesIn,
        SearchRequest searchRequest,
        CancellationToken cancellationToken)
    {
        if (ApplyTotalAlias(meta, searchRequest.IncludeTotal, out var includeTotal) is { } totalError)
        {
            return ValueTask.FromResult<HostCallResult>(totalError);
        }

        if (includeTotal != searchRequest.IncludeTotal)
        {
            searchRequest = searchRequest with { IncludeTotal = includeTotal };
        }

        return access.ExecuteReadAsync(
            invocation,
            new AppDataReadOptions(bindingName, EndpointGroups.Search, bytesIn, collection),
            async (ctx, ct) => await ctx.Scoped.SearchAsync(collection, searchRequest, ct).ConfigureAwait(false) switch
            {
                QueryResponse page => AppDataReadResult.Ok(SerializeQueryPage(page, out var bytesOut), page.Items.Count, bytesOut),
                CollectionNotFound missing => AppDataReadResult.CollectionMissing(missing.Name),
                HostFailure failure => AppDataReadResult.Failed(failure),
            },
            cancellationToken);
    }

    public ValueTask<HostCallResult> VectorSearchAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (CheckPayloadSize(request, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        if (!AppDataAccess.TryReadCollection(request.Meta, out var collection, out var collectionError))
        {
            return ValueTask.FromResult<HostCallResult>(collectionError!);
        }

        return DeserializeBody<VectorSearchRequest>(request.Meta) switch
        {
            HostFailure parseFailure => ValueTask.FromResult<HostCallResult>(parseFailure),
            VectorSearchRequest vectorRequest => access.ExecuteReadAsync(
                invocation,
                new AppDataReadOptions(bindingName, EndpointGroups.Search, bytesIn, collection),
                async (ctx, ct) => await ctx.Scoped.VectorSearchAsync(collection, vectorRequest, ct).ConfigureAwait(false) switch
                {
                    VectorSearchResult result => AppDataReadResult.Ok(AppDataAccess.ToJsonElement(result.Response, out var bytesOut), result.RowsRead, bytesOut),
                    CollectionNotFound missing => AppDataReadResult.CollectionMissing(missing.Name),
                    HostFailure failure => AppDataReadResult.Failed(failure),
                },
                cancellationToken),
        };
    }

    public ValueTask<HostCallResult> TenantAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (CheckPayloadSize(request, out var bytesIn) is { } sizeFailure)
        {
            return ValueTask.FromResult<HostCallResult>(sizeFailure);
        }

        if (!AppDataAccess.TryReadBinding(request.Meta, out var bindingName, out var bindingError))
        {
            return ValueTask.FromResult<HostCallResult>(bindingError!);
        }

        return ReadOptionalString(request.Meta, "externalId") switch
        {
            HostFailure externalFailure => ValueTask.FromResult<HostCallResult>(externalFailure),
            OptionalText externalId => access.RecordTenantLookupAsync(invocation, bindingName, externalId.Value, bytesIn, cancellationToken),
        };
    }
}
