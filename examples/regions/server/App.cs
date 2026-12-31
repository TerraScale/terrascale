using System.Diagnostics;
using System.Text.Json.Serialization;
using TerraScale.Guest;

public sealed record Rate(long Minute, int Count, long Expires);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Rate))]
internal sealed partial class ServerJson : JsonSerializerContext;

public static partial class App
{
    const string Board = "notes";
    const string Rates = "rates";
    static long LastStream;

    static readonly Router Routes = new Router()
        .Get("/", _ => AppResponse.Html(Pages.Home))
        .Get("/regions", _ => AppResponse.Html(Pages.Board(ReadBoard(initial: true).Board)))
        .Get("/regions/discover", _ => Discover())
        .Get("/regions/live", _ => new LiveBuilder("render_board").Watch(Board).Share("board")
            .Signals(ReadBoard(), BoardJson.Default.Snapshot).Build())
        .Post("/regions/write", Write)
        .Options("/regions/live", _ => AppResponse.NoContent())
        .Options("/regions/write", _ => AppResponse.NoContent())
        .Get("/regions/inside", Panel)
        .Post("/regions/inside", Action)
        .Get("/regions/export", Download)
        .Head("/regions/export", Download)
        .Post("/regions/upload", Upload)
        .Get("/regions/mine", Mine)
        .Get("/regions/feed", Feed)
        .Get("/regions/summary", _ => AppResponse.Json(ReadBoard(), BoardJson.Default.Snapshot).Cache(10,"board"))
        .Fallback(_ => AppResponse.NotFound("Missing"));

    public static int Handle() => AppRuntime.RunHandle(r =>
    {
        DatabaseMs = 0;
        var start = Stopwatch.GetTimestamp();
        var response = Routes.Dispatch(r);
        if (DatabaseMs > 0 && r.Path is "/regions" or "/regions/write" or "/regions/inside")
            response = response.WithHeader("Server-Timing", FormattableString.Invariant($"db;dur={DatabaseMs:F2}, app;dur={Math.Max(0, Stopwatch.GetElapsedTime(start).TotalMilliseconds - DatabaseMs):F2}")).WithHeader("Timing-Allow-Origin", "*");
        if (r.Path == "/regions/live" && r.Method == "GET" && Now > LastStream + 30)
        {
            LastStream = Now;
            Record(22,"Stream opened at " + DateTimeOffset.FromUnixTimeSeconds(Now).ToString("HH:mm:ss") + " UTC");
        }
        return r.Path is "/regions/live" or "/regions/write"
            ? response.Cors("*", "GET, POST, OPTIONS", "Content-Type", "X-TerraScale-Region").WithHeader("Cache-Control", "no-store")
            : response;
    });

    public static int Render() => AppRuntime.RunLiveRender(_ =>
        new LiveRenderResponse().Signals(ReadBoard(), BoardJson.Default.Snapshot));

    static double DatabaseMs;

    static T Timed<T>(Func<T> call)
    {
        var start = Stopwatch.GetTimestamp();
        try { return call(); }
        finally { DatabaseMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
    }

    static Snapshot ReadBoard(bool initial = false)
    {
        var result = Timed(() => Host.Db.Query(Board, new DbQuery().Limit(5)));
        if (result is HostError error)
        {
            if (!initial) throw new InvalidOperationException(error.Message);
            Host.Log.Info(error.Code);
            return new Snapshot([]);
        }
        var notes = new List<BoardNote>();
        if (result is DocumentPage page)
            foreach (var row in page.Items)
                switch (row.Decode(BoardJson.Default.BoardNote))
                {
                    case BoardNote note when Token(note.Token) && note.Index is >= 0 and <= 4 && note.Text != null:
                        notes.Add(note);
                        break;
                    case HostError failure when initial: Host.Log.Info(failure.Code); break;
                    case HostError failure: throw new InvalidOperationException(failure.Message);
                }
        return new Snapshot(notes.ToArray());
    }

    static bool Token(string? s) => s is { Length: >= 8 and <= 32 } && s.All(char.IsAsciiLetterOrDigit);

    static AppResponse Write(AppRequest r)
    {
        if (r.Body.Length > 1200 || r.ReadJson(BoardJson.Default.Edit) is not Edit edit ||
            !Token(edit.Visitor) || !Token(edit.Token) || edit.Index is < 0 or > 4 ||
            edit.X is < 0 or > 100 || edit.Y is < 0 or > 100 || edit.Color is < 0 or > 3)
            return AppResponse.BadRequest("Invalid edit");
        if (edit.Text is not { Length: <= 60 } || edit.Text.Any(char.IsControl))
            return AppResponse.BadRequest("Use up to 60 characters");
        var now = DateTimeOffset.Parse(r.Time).ToUnixTimeSeconds();
        var note = new BoardNote(edit.Token, edit.Index, edit.X, edit.Y, edit.Color, edit.Text, now + 900);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var tx = new DbTransactionBuilder();
            var refused = Limit(tx, now, (edit.Visitor, 450), ("total" + edit.Token[0] % 32, 600));
            if (refused != null) return refused;
            tx.Upsert(Board, "note" + edit.Index, note, BoardJson.Default.BoardNote);
            switch (Timed(() => Host.Db.Transaction(tx)))
            {
                case TransactionResponse:
                    if (Apps.PurgeCache(["board"], []) is HostError purge) Host.Log.Info(purge.Code);
                    return AppResponse.Text("Saved");
                case HostError e when !e.IsConflict && !e.IsPreconditionFailed: return Busy(e);
            }
        }
        return AppResponse.Text("Board busy. Try again.", 503);
    }

    static AppResponse Busy(HostError error)
    {
        Host.Log.Info(error.Code);
        return AppResponse.Text("Board busy. Try again.", 503);
    }

    static AppResponse? Limit(DbTransactionBuilder tx, long now, params (string Id, int Max)[] limits)
    {
        var read = Timed(() => Host.Db.GetMany(Rates, limits.Select(limit => limit.Id).ToArray()));
        if (read is HostError error) return Busy(error);
        var minute = now / 60;
        if (read is IReadOnlyList<Document?> current)
            for (var i = 0; i < limits.Length; i++)
            {
                var (id, max) = limits[i];
                var next = new Rate(minute, 1, now + 900);
                if (current[i] is Document doc)
                {
                    var decoded = doc.Decode(ServerJson.Default.Rate);
                    if (decoded is HostError failure) return Busy(failure);
                    if (decoded is Rate rate && rate.Minute == minute) next = next with { Count = rate.Count + 1 };
                    if (next.Count > max) return AppResponse.Text("Write limit reached. Try again next minute.", 429);
                    tx.Update(Rates, id, next, ServerJson.Default.Rate, doc.UpdatedAt);
                }
                else tx.Insert(Rates, next, ServerJson.Default.Rate, id);
            }
        return null;
    }

    public static int Prune() => AppRuntime.RunCron(e =>
    {
        var cutoff = DateTimeOffset.Parse(e.ScheduledAt).ToUnixTimeSeconds();
        foreach (var collection in new[] { Board, Rates, Activity, Archives, Private })
            if (Host.Db.BulkDelete(collection, DbFilter.Lt("expires", cutoff)) is HostError error)
                return new BackgroundFailure(error.Message);
        return CleanFiles(cutoff);
    });
}
