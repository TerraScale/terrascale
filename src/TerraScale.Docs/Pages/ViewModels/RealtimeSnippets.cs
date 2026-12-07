namespace TerraScale.Docs.Pages.ViewModels;

internal static class RealtimeSnippets
{
    public const string S01 = """
        {
          "capabilities": {
            "live": {
              "enabled": true,
              "protocol": "ts-live/1",
              "maxQueriesPerStream": 16,
              "maxRowsPerQuery": 500,
              "formats": ["json", "datastar"],
              "consistency": "database-snapshot"
            }
          }
        }
        """;

    public const string S02 = """
        {
          "queries": {
            "open": {
              "collection": "tickets",
              "where": { "status": "open", "priority": { "$in": ["high", "urgent"] } },
              "sort": ["-createdAt"],
              "include": ["assignee"],
              "select": ["title", "priority", "assignee_id"],
              "limit": 50,
              "total": true
            },
            "ticket": { "collection": "tickets", "id": "t_42", "include": ["comments"] },
            "hits": { "collection": "tickets", "search": "printer jam", "limit": 20 },
            "byStatus": {
              "collection": "tickets",
              "aggregate": { "groupBy": ["status"], "metrics": [{ "as": "n", "function": "Count" }] }
            }
          }
        }
        """;

    public const string S03 = """
        event: live
        id: eu-1:0:1842
        data: {"w":{"e":0,"n":"eu-1","s":1842,"vv":{"eu-1":1842,"us-1":977}},"q":{"open":{"d":"P0b7uN2cQ4w","total":13,"rm":["t_17"],"put":[{"id":"t_51","h":"c2VmY2xvdWQ","createdAt":"2026-12-03T10:04:00+00:00","updatedAt":"2026-12-03T10:04:00+00:00","data":{"title":"VPN down","priority":"urgent"}}],"chg":[["t_42","b8Hq2LmR0sY",[["=",["updatedAt"],"2026-12-03T10:04:01+00:00"],["=",["data","priority"],"urgent"],["-",["data","eta"]]]]],"mv":[["t_51",null],["t_42","t_51"]]}}}
        """;

    public const string S04 = """
        {
          "queries": { "open": { "collection": "tickets", "where": { "status": "open" }, "sort": ["-createdAt"], "limit": 50 } },
          "resume": {
            "open": { "d": "P0b7uN2cQ4w", "rows": { "t_51": "c2VmY2xvdWQ", "t_42": "b8Hq2LmR0sY" } }
          }
        }
        """;

    public const string S05 = """
        curl -N -G "$TS_URL/databases/main/collections/tickets/live" \
          -H "Authorization: Bearer $TS_KEY" \
          --data-urlencode 'where={"status":"open"}' \
          --data-urlencode 'sort=-createdAt' \
          --data-urlencode 'limit=25' \
          --data-urlencode 'total=true'
        """;

    public const string S06 = """"
        using TerraScale.Endpoints.Datastar;
        using TerraScale.Sdk;

        static async Task StreamOpenTicketsAsync(DatastarWriter writer, DatabaseClient db, CancellationToken ct)
        {
            await using var live = db.Live();
            using var open = live.Query<Ticket>("open", "tickets", q => q
                .Where(Filter.Eq("status", "open"))
                .SortByDesc("createdAt")
                .Limit(50)
                .Total());

            await foreach (var change in open.ChangesAsync(ct))
            {
                switch (change)
                {
                    case LiveReset<Ticket> reset:
                    {
                        var id = EventId(reset.Result.Watermark);
                        await writer.PatchComponentAsync<TicketList>(List(reset.Result.Items), "#tickets", DatastarPatchMode.Outer, id, ct);
                        await writer.PatchSignalsAsync($$"""{"_openTotal":{{reset.Result.Total ?? 0}}}""", false, id, ct);
                        break;
                    }
                    case LiveDelta<Ticket> delta:
                    {
                        var id = EventId(delta.Watermark);
                        foreach (var op in delta.Ops)
                        {
                            switch (op)
                            {
                                case RowInserted<Ticket> inserted:
                                    await PlaceAsync(writer, inserted.Row, inserted.AfterId, id, ct);
                                    break;
                                case RowUpdated<Ticket> updated:
                                    await writer.PatchComponentAsync<TicketRow>(Row(updated.Row), $"#row-{updated.Id}", DatastarPatchMode.Outer, id, ct);
                                    break;
                                case RowRemoved removed:
                                    await writer.RemoveElementsAsync($"#row-{removed.Id}", id, ct);
                                    break;
                                case RowMoved moved when open.Current.ById.TryGetValue(moved.Id, out var row):
                                    await writer.RemoveElementsAsync($"#row-{moved.Id}", id, ct);
                                    await PlaceAsync(writer, row, moved.AfterId, id, ct);
                                    break;
                            }
                        }
                        await writer.PatchSignalsAsync($$"""{"_openTotal":{{delta.Total ?? 0}}}""", false, id, ct);
                        break;
                    }
                    case LiveFailed { Error.Retryable: false }:
                        return;
                    case LiveFailed:
                        break;
                }
            }

            static ValueTask PlaceAsync(DatastarWriter writer, TypedDocument<Ticket> row, string? afterId, string id, CancellationToken ct) =>
                afterId is { } anchor
                    ? writer.PatchComponentAsync<TicketRow>(Row(row), $"#row-{anchor}", DatastarPatchMode.After, id, ct)
                    : writer.PatchComponentAsync<TicketRow>(Row(row), "#tickets", DatastarPatchMode.Prepend, id, ct);

            static string EventId(LiveWatermark? w) => w is null ? "" : $"{w.Node}:{w.Epoch}:{w.Seq}";
        }
        """";

    public const string S07 = """
        <section data-init="@get('/tickets/live', {requestCancellation: 'cleanup', retry: 'error'})">
          <h2>Open tickets <span data-text="$_openTotal"></span></h2>
          <ul id="tickets"></ul>
        </section>
        """;

    public const string S08 = """
        GET /projects/{projectId}/databases/main/collections/tickets/live?mode=aggregate&where={"status":"open"}&format=datastar&signal=_openCount
        """;

    public const string S09 = """
        event: datastar-patch-signals
        id: eu-1:0:1842
        data: signals {"_openCount":{"count":12}}
        """;

    public const string S10 = """
        <div data-init="@get('/projects/01JFPROJ.../databases/main/collections/tickets/live?mode=aggregate&format=datastar&signal=_openCount&where=%7B%22status%22%3A%22open%22%7D')">
          Open tickets: <span data-text="$_openCount?.count ?? '…'"></span>
        </div>
        """;

    public const string S11 = """
        GET /databases/{database}/collections/{collection}/events
        Accept: text/event-stream
        Authorization: Bearer ts_key_...
        """;

    public const string S12 = """
        curl -N "$TS_URL/databases/main/collections/posts/events?afterSeq=0" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Accept: text/event-stream'
        """;

    public const string S13 = """
        curl -N "$TS_URL/databases/main/events?events=update,delete&documentId=01JFPOST..." \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Accept: text/event-stream'
        """;

    public const string S14 = """
        : subscribed

        event: insert
        id: 43:1733220000000123
        retry: 1000
        data: {"seq":43,"hlc":1733220000000123,"opId":"01JF...","originNode":"eu-1","eventType":"insert","database":"main","collection":"posts","documentId":"01JFPOST...","document":{"title":"Hello TerraScale","views":0},"timestamp":"2026-12-03T10:00:10+00:00"}

        : heartbeat
        """;

    public const string S15 = """
        event: shutdown
        retry: 5000
        data: {"reason":"server_shutting_down","lastEventId":"43:1733220000000123"}
        """;
}
