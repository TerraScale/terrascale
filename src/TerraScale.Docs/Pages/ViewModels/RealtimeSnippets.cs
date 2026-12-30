using TerraScale.Ui.Runtime;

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
        id: <event-id>
        data: {"q":{"open":{"d":"P0b7uN2cQ4w","total":13,"rm":["t_17"],"put":[{"id":"t_51","h":"c2VmY2xvdWQ","createdAt":"2026-12-03T10:04:00+00:00","updatedAt":"2026-12-03T10:04:00+00:00","data":{"title":"VPN down","priority":"urgent"}}],"chg":[["t_42","b8Hq2LmR0sY",[["=",["updatedAt"],"2026-12-03T10:04:01+00:00"],["=",["data","priority"],"urgent"],["-",["data","eta"]]]]],"mv":[["t_51",null],["t_42","t_51"]]}}}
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
        using System.Net;
        using TerraScale;

        public static class OpenTickets
        {
            public static async Task StreamAsync(HttpResponse response, DatabaseClient db, CancellationToken ct)
            {
                response.ContentType = "text/event-stream";
                response.Headers.CacheControl = "no-cache";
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
                            var id = Guid.NewGuid().ToString("N");
                            await PatchElementsAsync(response, id, "#tickets", "outer", ListHtml(reset.Result.Items), ct);
                            await PatchSignalsAsync(response, id, $$"""{"_openTotal":{{reset.Result.Total ?? 0}}}""", ct);
                            break;
                        }
                        case LiveDelta<Ticket> delta:
                        {
                            var id = Guid.NewGuid().ToString("N");
                            foreach (var op in delta.Ops)
                            {
                                switch (op)
                                {
                                    case RowInserted<Ticket> inserted:
                                        await PlaceAsync(response, id, inserted.Row, inserted.AfterId, ct);
                                        break;
                                    case RowUpdated<Ticket> updated:
                                        await PatchElementsAsync(response, id, $"#row-{updated.Id}", "outer", RowHtml(updated.Row), ct);
                                        break;
                                    case RowRemoved removed:
                                        await PatchElementsAsync(response, id, $"#row-{removed.Id}", "remove", null, ct);
                                        break;
                                    case RowMoved moved when open.Current.ById.TryGetValue(moved.Id, out var row):
                                        await PatchElementsAsync(response, id, $"#row-{moved.Id}", "remove", null, ct);
                                        await PlaceAsync(response, id, row, moved.AfterId, ct);
                                        break;
                                }
                            }
                            await PatchSignalsAsync(response, id, $$"""{"_openTotal":{{delta.Total ?? 0}}}""", ct);
                            break;
                        }
                        case LiveFailed { Error.Retryable: false }:
                            return;
                        case LiveFailed:
                            break;
                    }
                }

                static Task PlaceAsync(HttpResponse response, string id, TypedDocument<Ticket> row, string? afterId, CancellationToken ct) =>
                    afterId is { } anchor
                        ? PatchElementsAsync(response, id, $"#row-{anchor}", "after", RowHtml(row), ct)
                        : PatchElementsAsync(response, id, "#tickets", "prepend", RowHtml(row), ct);

                static string ListHtml(IEnumerable<TypedDocument<Ticket>> rows) =>
                    $"""<ul id="tickets">{string.Concat(rows.Select(RowHtml))}</ul>""";

                static string RowHtml(TypedDocument<Ticket> row) =>
                    $"""<li id="row-{row.Id}">{WebUtility.HtmlEncode(row.Data.Title)}</li>""";

            }

            static async Task PatchElementsAsync(HttpResponse response, string id, string selector, string mode, string? html, CancellationToken ct)
            {
                var frame = $"event: datastar-patch-elements\nid: {id}\ndata: selector {selector}\ndata: mode {mode}\n";
                if (html is not null)
                {
                    frame += $"data: elements {html}\n";
                }

                await response.WriteAsync(frame + "\n", ct);
                await response.Body.FlushAsync(ct);
            }

            static async Task PatchSignalsAsync(HttpResponse response, string id, string signals, CancellationToken ct)
            {
                await response.WriteAsync($"event: datastar-patch-signals\nid: {id}\ndata: signals {signals}\n\n", ct);
                await response.Body.FlushAsync(ct);
            }
        }

        public sealed record Ticket(string Title, string Status);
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
        id: <event-id>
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
        id: <event-id>
        retry: 1000
        data: {"eventType":"insert","database":"main","collection":"posts","documentId":"01JFPOST...","document":{"title":"Hello TerraScale","views":0},"timestamp":"2026-12-03T10:00:10+00:00"}

        : heartbeat
        """;

    public const string S15 = """
        event: shutdown
        retry: 5000
        data: {"reason":"server_shutting_down","lastEventId":"43:1733220000000123"}
        """;

    public static IReadOnlyList<DocsCodeTab> Watch { get; } =
    [
        new("React", "TSX", """
            import { useWatch } from 'terrascale/react';

            export function OpenTickets() {
              const { items, status, error } = useWatch(
                tickets.query().whereEq('status', 'open').sort('dueAt').limit(50),
              );

              if (error) return <p role="alert">{error.message}</p>;
              if (status === 'connecting') return <p>Loading…</p>;
              return <ul>{items.map((row) => <li key={row.id}>{row.data.title}</li>)}</ul>;
            }
            """),
        new("TypeScript", "TypeScript", """
            function watchOpenTickets() {
              const open = tickets.query().whereEq('status', 'open').sort('dueAt').limit(50).watch();
              const update = () => {
                const { items, status, error } = open.get();
                render(items, status, error);
              };
              const unsubscribe = open.subscribe(update);
              update();
              return () => {
                unsubscribe();
                open.close();
              };
            }
            """),
        new(".NET", "C#", """
            await foreach (var result in tickets.Query()
                .WhereEq("status", "open")
                .SortBy("dueAt")
                .Limit(50)
                .WatchAsync(cancellationToken))
            {
                Render(result.Items, result.Status, result.Error);
            }
            """),
        new("Go", "Go", """
            open, err := tickets.Query().
                WhereEq("status", "open").
                Sort("dueAt", terrascale.Asc).
                Limit(50).
                Watch(ctx, nil)
            if err != nil {
                return err
            }
            defer open.Close()

            changes, stop := open.Changes()
            defer stop()
            render(open.Get())
            for range changes {
                render(open.Get())
            }
            return ctx.Err()
            """),
        new("Rust", "Rust", """
            let mut open = tickets
                .query()
                .where_eq("status", "open")
                .sort("dueAt", SortDirection::Asc)
                .limit(50)
                .watch(LiveSessionOptions::default())?;

            while let Some(snapshot) = open.changed().await {
                render(snapshot.items(), snapshot.status, snapshot.error.as_ref());
            }
            open.close();
            """),
        new("Python", "Python", """
            with tickets.query().where_eq("status", "open").sort("dueAt").limit(50).watch() as watch:
                for result in watch:
                    render(result.items)

            async with tickets.query().where_eq("status", "open").sort("dueAt").limit(50).watch() as watch:
                async for result in watch:
                    render(result.items)
            """),
        new("Swift", "Swift", """
            func watchOpenTickets() -> () -> Void {
                let watcher = Task {
                    for try await result in tickets.query().whereEq("status", "open").sort("dueAt").limit(50).watch() {
                        render(result.items)
                    }
                }
                return { watcher.cancel() }
            }
            """),
        new("Kotlin", "Kotlin", """
            fun watchOpenTickets(scope: CoroutineScope): () -> Unit {
                val job = scope.launch {
                    tickets.query().whereEq("status", "open").sort("dueAt").limit(50).watch().collect { result ->
                        render(result.items)
                    }
                }
                return { job.cancel() }
            }
            """),
        new("Dart", "Dart", """
            Future<void> Function() watchOpenTickets() {
              final subscription = tickets.query().whereEq('status', 'open').sort('dueAt').limit(50).watch().listen(
                (result) => render(result.items),
                onError: (Object error) => showError(error),
              );
              return subscription.cancel;
            }
            """),
        new("Blood", "Blood", """
            tickets.query().filter(terrascale.Filter.eq("status", "open")).sort("dueAt").limit(50).watch { result =>
                render(result.items)
                if is_closed() { .Stop } else { .Continue }
            }?
            """),
    ];

    public const string S16 = """
        curl -N "$TS_URL/databases/main/live" \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"snapshots":true,"queries":{"open":{"collection":"tickets","where":{"status":"open"},"sort":["dueAt"],"limit":50,"total":true}}}'
        """;

    public const string S17 = """
        event: live
        id: <event-id>
        data: {"q":{"open":{"d":"Vb1x9QeT2mA","reset":true,"total":2,"put":[{"id":"t_42","h":"b8Hq2LmR0sY","createdAt":"2026-12-03T10:00:00+00:00","updatedAt":"2026-12-03T10:04:01+00:00","data":{"title":"Printer jam","dueAt":"2026-12-04"}},{"id":"t_51","h":"c2VmY2xvdWQ","createdAt":"2026-12-03T10:04:00+00:00","updatedAt":"2026-12-03T10:04:00+00:00","data":{"title":"VPN down","dueAt":"2026-12-05"}}]}},"w":{"e":0,"n":"<node>","s":42,"vv":{"<node>":42}}}

        event: live
        id: <event-id>
        data: {"q":{"open":{"d":"9kq0Lw3sUeY","reset":true,"total":0}},"w":{"e":0,"n":"<node>","s":43,"vv":{"<node>":43}}}

        event: live
        id: <event-id>
        data: {"q":{},"w":{"e":0,"n":"<node>","s":44,"vv":{"<node>":44}}}
        """;

    public static IReadOnlyList<DocsCodeTab> Channels { get; } =
    [
        new("TypeScript", "TypeScript", """
            const rt = db.realtime();
            const room = rt.channel<{ text: string }, { name: string }>('room:lobby');
            room.on('chat', (data) => console.log('chat:', data.text));
            room.onPresence((members) => console.log('present:', members.length));
            await room.ready();
            room.track({ name: 'alice' });
            room.broadcast('chat', { text: 'hello' });
            """),
        new(".NET", "C#", """
            await using var room = db.Channel("room:lobby").Subscribe();
            await room.WaitSubscribedAsync(ct);
            await room.TrackAsync(JsonSerializer.SerializeToElement(new { name = "alice" }), ct);
            await room.BroadcastAsync("chat", JsonSerializer.SerializeToElement(new { text = "hello" }), ct);
            await foreach (var signal in room.ReadAllAsync(ct))
            {
                Console.WriteLine(signal);
            }
            """),
        new("Go", "Go", """
            socket, err := db.ConnectChannels(ctx, nil)
            if err != nil { return err }
            defer socket.Close()
            room, err := socket.Join(ctx, "room:lobby")
            if err != nil { return err }
            defer room.Leave()
            _ = room.Track(map[string]any{"name": "alice"})
            _ = room.Broadcast("chat", map[string]any{"text": "hello"})
            for ev := range room.Events() {
                fmt.Println(ev.Op, ev.Event, string(ev.Data))
            }
            """),
        new("Rust", "Rust", """
            let socket = db.connect_channels(ChannelSocketOptions::default()).await?;
            let mut room = socket.join("room:lobby").await?;
            room.track(&serde_json::json!({ "name": "alice" })).await?;
            room.broadcast("chat", &serde_json::json!({ "text": "hello" })).await?;
            while let Some(ev) = room.recv().await {
                println!("{:?}", ev);
            }
            """),
        new("Python", "Python", """
            socket = db.connect_channels()
            room = socket.join("room:lobby")
            room.track({"name": "alice"})
            room.broadcast("chat", {"text": "hello"})
            while (ev := room.recv(timeout=10.0)) is not None:
                print(ev.op, ev.event, ev.data)
            room.leave()
            socket.close()
            """),
        new("Dart", "Dart", """
            final socket = await db.connectChannels();
            final room = await socket.join('room:lobby');
            room.track({'name': 'alice'});
            room.broadcast('chat', {'text': 'hello'});
            await for (final ev in room.events) {
              print('${ev.op} ${ev.event} ${ev.data}');
            }
            await room.leave();
            await socket.close();
            """),
        new("Kotlin", "Kotlin", """
            val socket = db.connectChannels()
            val room = socket.join("room:lobby")
            room.track(buildJsonObject { put("name", "alice") })
            room.broadcast("chat", buildJsonObject { put("text", "hello") })
            room.events.collect { ev ->
                println("${ev.op} ${ev.event} ${ev.data}")
            }
            room.leave()
            socket.close()
            """),
        new("Swift", "Swift", """
            let socket = try await db.connectChannels()
            let room = try await socket.join("room:lobby")
            try await room.track(.object(["name": .string("alice")]))
            try await room.broadcast("chat", data: .object(["text": .string("hello")]))
            for await ev in room.events {
                print(ev.op, ev.event ?? "", ev.data ?? .null)
            }
            await room.leave()
            await socket.close()
            """),
        new("Blood", "Blood", """
            let ch = terrascale.ChannelConn.connect(url, db, api_key, terrascale.ChannelOptions.new())?
            defer ch.close(1000)
            ch.subscribe("room:lobby", deadline)?
            ch.track("room:lobby", "{\"name\":\"alice\"}", deadline)?
            ch.broadcast("room:lobby", "chat", "{\"text\":\"hello\"}", deadline)?
            if ch.next(deadline)? is .Some(frame) {
                let _ = try std.sys.Stdio.write_out("${frame}\n")
            }
            """),
        new("HTTP", "Shell", """
            curl -sS -X POST "$TS_URL/databases/main/channels/room:lobby/broadcast" \
              -H "Authorization: Bearer $TS_KEY" \
              -H "Content-Type: application/json" \
              -d '{"event":"chat","data":{"text":"hello"}}'

            curl -sS "$TS_URL/projects/$TS_PROJECT/channels" \
              -H "Authorization: Bearer $TS_KEY"
            """),
        new("WebSocket", "JSON", """
            {"op":"subscribe","channel":"room:lobby"}
            {"op":"track","channel":"room:lobby","data":{"name":"alice"}}
            {"op":"broadcast","channel":"room:lobby","event":"chat","data":{"text":"hello"}}
            {"op":"untrack","channel":"room:lobby"}
            {"op":"unsubscribe","channel":"room:lobby"}
            """),
    ];
}
