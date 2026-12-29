using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TerraScale.Guest;

public static partial class App
{
    const string Board = "notes";
    const string Rates = "rates";

    [UnmanagedCallersOnly(EntryPoint = "handle")]
    public static int Handle() => AppRuntime.RunHandle(r => r.Method == "GET" && r.Path == "/regions/discover" ? Discover() : Serve(r)
        .WithHeader("Access-Control-Allow-Origin", "*")
        .WithHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
        .WithHeader("Access-Control-Allow-Headers", "Content-Type")
        .WithHeader("Access-Control-Expose-Headers", "X-TerraScale-Region")
        .WithHeader("Cache-Control", "no-store"));

    static AppResponse Serve(AppRequest r) => (r.Method, r.Path) switch
    {
        ("OPTIONS", "/regions/live" or "/regions/write") => AppResponse.NoContent(),
        ("GET", "/") => AppResponse.Html(Pages.Home),
        ("GET", "/regions" or "/regions/") => AppResponse.Html(Pages.Board),
        ("GET", "/regions/live") => new LiveBuilder("render_board").Watch(Board).Signals(Snapshot).Build(),
        ("POST", "/regions/write") => Write(r),
        _ => AppResponse.Text("Missing", 404)
    };

    [UnmanagedCallersOnly(EntryPoint = "render_board")]
    public static int Render() => AppRuntime.RunLiveRender(_ => new LiveRenderResponse().Signals(Snapshot));

    static void Snapshot(Utf8JsonWriter w)
    {
        if (Host.Db.Query(Board, new DbQuery().Limit(5)) is not DocumentPage page)
            throw new InvalidOperationException();
        w.WriteStartObject();
        var rows = new StringBuilder();
        foreach (var d in page.Items)
            rows.Append(d["value"]).Append(';');
        w.WriteString("board", rows.ToString());
        w.WriteEndObject();
    }

    static bool Number(string s, int max) => int.TryParse(s, out var n) && n >= 0 && n <= max && n.ToString() == s;
    static bool Token(string s) => s.Length is >= 8 and <= 32 && s.All(char.IsAsciiLetterOrDigit);

    static AppResponse Write(AppRequest r)
    {
        if (r.Body.Length > 900) return AppResponse.Text("Invalid edit", 400);
        var p = r.BodyText.Split(',');
        if (p.Length != 7 || !Token(p[0]) || !Token(p[1]) ||
            !Number(p[2], 4) || !Number(p[3], 100) || !Number(p[4], 100) || !Number(p[5], 3))
            return AppResponse.Text("Invalid edit", 400);
        var text = Uri.UnescapeDataString(p[6]);
        if (text.Length > 60 || text.Any(char.IsControl)) return AppResponse.Text("Use up to 60 characters", 400);
        p[6] = Uri.EscapeDataString(text);
        var value = string.Join(',', p, 1, 6);
        var now = DateTimeOffset.Parse(r.Time).ToUnixTimeSeconds();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var tx = new DbTransactionBuilder();
            if (!Allow(tx, p[0], now, 150) || !Allow(tx, "total" + p[1][0] % 32, now, 200))
                return AppResponse.Text("Write limit reached. Try again next minute.", 429);
            tx.Upsert(Board, "note" + p[2], w =>
            {
                w.WriteStartObject();
                w.WriteString("value", value);
                w.WriteNumber("expires", now + 900);
                w.WriteEndObject();
            });
            if (Host.Db.Transaction(tx) is TransactionResponse) return AppResponse.Text("Saved");
        }
        return AppResponse.Text("Board busy. Try again.", 503);
    }

    static bool Allow(DbTransactionBuilder tx, string id, long now, int max)
    {
        var current = Host.Db.Get(Rates, id);
        if (current is HostError) return false;
        var doc = current is Document d ? d : null;
        var minute = now / 60;
        var count = doc?["minute"] == minute.ToString() ? int.Parse(doc["count"]) : 0;
        if (count >= max) return false;
        void Save(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteNumber("minute", minute);
            w.WriteNumber("count", count + 1);
            w.WriteNumber("expires", now + 900);
            w.WriteEndObject();
        }
        if (doc == null) tx.Insert(Rates, Save, id);
        else tx.Update(Rates, id, Save, doc.UpdatedAt);
        return true;
    }

    [UnmanagedCallersOnly(EntryPoint = "on_cron")]
    public static int Prune() => AppRuntime.RunCron(e =>
    {
        var cutoff = DateTimeOffset.Parse(e.ScheduledAt).ToUnixTimeSeconds();
        foreach (var collection in new[] { Board, Rates })
            if (Host.Db.BulkDelete(collection, DbFilter.Lt("expires", cutoff)) is HostError error)
                return new BackgroundFailure(error.Message);
        return BackgroundOk.Value;
    });
}
