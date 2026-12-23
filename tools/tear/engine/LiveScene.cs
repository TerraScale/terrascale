using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

internal sealed class LiveScene(LiveNode from, LiveNode to, int seed)
{
    private const int SceneCount = 10;
    private const int ManyDocuments = 270;

    private readonly string _parents = "parents" + seed.ToString(CultureInfo.InvariantCulture);
    private readonly string _kids = "kids" + seed.ToString(CultureInfo.InvariantCulture);

    public async Task PlayAsync()
    {
        switch (seed % SceneCount)
        {
            case 0:
                await ReviveParentAsync(static (_, _) => Task.CompletedTask).ConfigureAwait(false);
                break;
            case 1:
                await ReviveParentAsync(static async (node, kids) => LiveNode.RequireServed(
                    await node.Engine.DropCollectionAsync(EngineHelpers.DatabaseKey, kids).ConfigureAwait(false), "drop the children")).ConfigureAwait(false);
                break;
            case 2:
                await ReviveParentAsync(static async (node, kids) => LiveNode.RequireServed(
                    await node.Engine.DropFieldAsync(EngineHelpers.DatabaseKey, kids, "parent_id").ConfigureAwait(false), "drop the reference")).ConfigureAwait(false);
                break;
            case 3:
                await ReviveInTreeAsync().ConfigureAwait(false);
                break;
            case 4:
                await DeleteInTreeAsync(OnDeleteAction.SetNull).ConfigureAwait(false);
                break;
            case 5:
                await DeleteInTreeAsync(OnDeleteAction.Cascade).ConfigureAwait(false);
                break;
            case 6:
                await ShareUniqueValueAsync(from, to).ConfigureAwait(false);
                break;
            case 7:
                await ChangeOutsideWindowAsync().ConfigureAwait(false);
                break;
            case 8:
                await WriteManyDocumentsAsync().ConfigureAwait(false);
                break;
            default:
                await ShareUniqueValueAsync(to, from).ConfigureAwait(false);
                break;
        }
    }

    private async Task ReviveParentAsync(Func<LiveNode, string, Task> changeSchema)
    {
        await CreateAsync(new CreateCollectionRequest(_parents)).ConfigureAwait(false);
        await CreateAsync(new CreateCollectionRequest(_kids, CollectionMode.Hybrid, [Parent(_parents, OnDeleteAction.Restrict)])).ConfigureAwait(false);
        await from.StoreAsync(_parents, "p1", """{"n":1}""").ConfigureAwait(false);
        if (!await ArrivesAsync(_kids).ConfigureAwait(false))
        {
            return;
        }

        await to.DeleteAsync(_parents, "p1").ConfigureAwait(false);
        var watch = await WatchAsync(_parents).ConfigureAwait(false);
        await from.StoreAsync(_kids, "k1", """{"parent_id":"p1"}""").ConfigureAwait(false);
        from.Clock.Advance(1);
        await changeSchema(from, _kids).ConfigureAwait(false);
        await SendAndCompareAsync(watch).ConfigureAwait(false);
    }

    private async Task ReviveInTreeAsync()
    {
        await CreateTreeAsync(OnDeleteAction.Restrict).ConfigureAwait(false);
        await from.StoreAsync(_parents, "p1", """{"n":1}""").ConfigureAwait(false);
        if (!await ArrivesAsync(_parents).ConfigureAwait(false))
        {
            return;
        }

        await to.DeleteAsync(_parents, "p1").ConfigureAwait(false);
        var watch = await WatchAsync(_parents).ConfigureAwait(false);
        await from.StoreAsync(_parents, "k1", """{"n":2,"parent_id":"p1"}""").ConfigureAwait(false);
        await SendAndCompareAsync(watch).ConfigureAwait(false);
    }

    private async Task DeleteInTreeAsync(OnDeleteAction action)
    {
        await CreateTreeAsync(action).ConfigureAwait(false);
        await from.StoreAsync(_parents, "p1", """{"n":3}""").ConfigureAwait(false);
        await from.StoreAsync(_parents, "k1", """{"n":1,"parent_id":"p1"}""").ConfigureAwait(false);
        if (!await ArrivesAsync(_parents).ConfigureAwait(false))
        {
            return;
        }

        var watch = await WatchAsync(_parents).ConfigureAwait(false);
        await to.DeleteAsync(_parents, "p1").ConfigureAwait(false);
        _ = await watch.RefreshAsync(to.Engine).ConfigureAwait(false);
    }

    private async Task ShareUniqueValueAsync(LiveNode first, LiveNode second)
    {
        await CreateAsync(new CreateCollectionRequest(
            _parents, CollectionMode.Schema, [new FieldDefinition("code", FieldType.Text, Unique: true), new FieldDefinition("n", FieldType.Whole)])).ConfigureAwait(false);
        if (!await ArrivesAsync(_parents).ConfigureAwait(false))
        {
            return;
        }

        await first.StoreAsync(_parents, first == from ? "a1" : "b1", first == from ? """{"code":"x","n":1}""" : """{"code":"x","n":2}""").ConfigureAwait(false);
        second.Clock.Advance(10);
        await second.StoreAsync(_parents, second == from ? "a1" : "b1", second == from ? """{"code":"x","n":1}""" : """{"code":"x","n":2}""").ConfigureAwait(false);
        var watch = await WatchAsync(_parents).ConfigureAwait(false);
        await SendAndCompareAsync(watch).ConfigureAwait(false);
        foreach (var id in new[] { "a1", "b1" })
        {
            to.Clock.Advance(1);
            LiveNode.RequireServed(await to.Engine.DeleteDocumentAsync(EngineHelpers.DatabaseKey, _parents, id).ConfigureAwait(false), "delete the winner");
            _ = await watch.RefreshAsync(to.Engine).ConfigureAwait(false);
        }
    }

    private async Task ChangeOutsideWindowAsync()
    {
        await CreateAsync(new CreateCollectionRequest(_parents)).ConfigureAwait(false);
        foreach (var id in new[] { "w0", "w1", "w2", "w3" })
        {
            await from.StoreAsync(_parents, id, """{"n":1}""").ConfigureAwait(false);
        }

        if (!await ArrivesAsync(_parents).ConfigureAwait(false))
        {
            return;
        }

        SortSpec[] byId = [new SortSpec("id")];
        var firstPage = await to.Engine.QueryAsync(EngineHelpers.DatabaseKey, _parents, new QueryRequest(Numbered(1), byId, Limit: 1)).ConfigureAwait(false);
        var cursor = firstPage is QueryResponse page ? page.NextCursor : null;
        var watch = new LiveWatch(new Dictionary<string, LiveQuerySpec>(StringComparer.Ordinal)
        {
            ["total"] = new(_parents, Query: new QueryRequest(Numbered(1), byId, Limit: 2), IncludeTotal: true),
            ["offset"] = new(_parents, Query: new QueryRequest(Numbered(1), byId, Limit: 2, Offset: 1, IncludeTotal: false)),
            ["cursor"] = new(_parents, Query: new QueryRequest(Numbered(1), byId, Limit: 2, Cursor: cursor, IncludeTotal: false)),
            ["one"] = new(_parents, DocumentId: "w0"),
        });
        _ = await watch.RefreshAsync(to.Engine).ConfigureAwait(false);
        foreach (var id in new[] { "w3", "w0", "w1" })
        {
            await to.DeleteAsync(_parents, id).ConfigureAwait(false);
            _ = await watch.RefreshAsync(to.Engine).ConfigureAwait(false);
        }
    }

    private async Task WriteManyDocumentsAsync()
    {
        await CreateAsync(new CreateCollectionRequest(_parents)).ConfigureAwait(false);
        if (!await ArrivesAsync(_parents).ConfigureAwait(false))
        {
            return;
        }

        var watch = await WatchAsync(_parents).ConfigureAwait(false);
        for (var i = 0; i < ManyDocuments; i++)
        {
            await to.StoreAsync(_parents, "d" + i.ToString(CultureInfo.InvariantCulture), """{"n":1}""").ConfigureAwait(false);
        }

        _ = await watch.RefreshAsync(to.Engine).ConfigureAwait(false);
        LiveNode.RequireServed(
            await to.Engine.DeleteManyAsync(EngineHelpers.DatabaseKey, _parents, new BulkDeleteRequest(Numbered(1))).ConfigureAwait(false), "remove the documents");
        _ = await watch.RefreshAsync(to.Engine).ConfigureAwait(false);
    }

    private Task CreateTreeAsync(OnDeleteAction action) =>
        CreateAsync(new CreateCollectionRequest(_parents, CollectionMode.Hybrid, [new FieldDefinition("n", FieldType.Whole), Parent(_parents, action)]));

    private async Task CreateAsync(CreateCollectionRequest request)
    {
        from.Clock.Advance(1);
        _ = EngineHelpers.RequireCreated(await from.Engine.CreateCollectionAsync(EngineHelpers.DatabaseKey, request).ConfigureAwait(false));
    }

    private async Task<bool> ArrivesAsync(string collection)
    {
        await from.SendAsync(to, int.MaxValue).ConfigureAwait(false);
        return await to.Engine.GetCollectionAsync(EngineHelpers.DatabaseKey, collection).ConfigureAwait(false) is CollectionDefinition;
    }

    private async Task<LiveWatch> WatchAsync(string collection)
    {
        var watch = new LiveWatch(new Dictionary<string, LiveQuerySpec>(StringComparer.Ordinal)
        {
            ["all"] = new(collection, Query: new QueryRequest()),
            ["first"] = new(collection, Query: new QueryRequest(Numbered(1), IncludeTotal: false)),
            ["second"] = new(collection, Query: new QueryRequest(Numbered(2), IncludeTotal: false)),
            ["child"] = new(collection, Query: new QueryRequest(new FilterNode(FilterOperator.Eq, "parent_id", EngineHelpers.ParseElement("\"p1\"")), IncludeTotal: false)),
        });
        _ = await watch.RefreshAsync(to.Engine).ConfigureAwait(false);
        return watch;
    }

    private async Task SendAndCompareAsync(LiveWatch watch)
    {
        await from.SendAsync(to, int.MaxValue).ConfigureAwait(false);
        _ = await watch.RefreshAsync(to.Engine).ConfigureAwait(false);
    }

    private static FieldDefinition Parent(string collection, OnDeleteAction action) =>
        new("parent_id", FieldType.Ref, RefCollection: collection, OnDelete: action);

    private static FilterNode Numbered(int value) =>
        new(FilterOperator.Eq, "n", EngineHelpers.ParseElement(value.ToString(CultureInfo.InvariantCulture)));
}
