using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using TerraScale.Guest;

public sealed record Observation(string Result, long Expires, string? Link = null);
public sealed record Archive(string Batch, string Text, double[] Layout, long Expires, bool Ready);
public sealed record Approval(bool Ready);
public sealed record Work(string Id, long Expires);
public sealed record Scheduled(string JobId, long Expires);
public sealed record Attachment(string Key, long Expires);
public sealed record Stamp(int X, int Y, int Color);
public sealed record NoteInput(string Text);
public sealed record NoteResult(bool Saved, string Status);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Observation))]
[JsonSerializable(typeof(Archive[]))]
[JsonSerializable(typeof(Approval))]
[JsonSerializable(typeof(Work))]
[JsonSerializable(typeof(Scheduled))]
[JsonSerializable(typeof(Attachment))]
[JsonSerializable(typeof(Stamp))]
[JsonSerializable(typeof(NoteInput))]
[JsonSerializable(typeof(NoteResult))]
[JsonSerializable(typeof(Description))]
internal sealed partial class LabJson : JsonSerializerContext;

public static partial class App
{
    const string Activity = "activity";
    const string Archives = "archives";
    const string Private = "private";
    const string Certificate = "REGIONS_CERT";
    const string Signing = "REGIONS_SIGNING";
    const string Lab = "/regions/inside";
    static readonly LabJson Types = LabJson.Default;
    static readonly BucketClient Files = Host.Bucket("files");
    static readonly (string Name, string Purpose)[] Rows =
    [
        ("HTTP routes", "Open this board inspector"),
        ("Cookies and forms", "Remember your export request"),
        ("HTML and assets", "Load the board stylesheet"),
        ("Read", "Read the current note slots together"),
        ("Filter and cursor", "Page through a saved layout"),
        ("Write", "Save the latest export activity"),
        ("Optimistic concurrency", "Update the export counter only if unchanged"),
        ("Bulk", "Archive a group of notes together"),
        ("Transactions", "Reserve a place in the export queue"),
        ("Analytics and search", "Count archived notes and find similar positions"),
        ("Tenancy", "Check this board’s database scope"),
        ("Auth", "Check the session and export preview flag"),
        ("Account links", "Sign in to keep a private text attachment"),
        ("Files", "Read the first bytes of a board export"),
        ("Uploads", "Attach a private text file for 15 minutes"),
        ("Queue", "Review a pending export before sending it"),
        ("Queue consumer", "Announce a finished export"),
        ("Jobs", "Render an export in the background"),
        ("Cron", "Remove expired notes and files"),
        ("Secrets and fetch", "Look up the platform’s region directory"),
        ("AI streaming", "Transform a public stream without a paid model"),
        ("Crypto", "Verify an export signature and sign a receipt"),
        ("Live and Datastar", "Watch the shared notes"),
        ("Rooms and sockets", "Join the export notification room"),
        ("Page cache", "Cache the public board summary until an edit"),
        ("App calls and discovery", "Send a stamp to Wall"),
        ("Menu, permissions and tools", "Advertise the note tool"),
        ("Payments", "Tip the board author"),
        ("Log and telemetry", "Report a failed export preview"),
        ("Instances", "Reuse the board inspector template"),
        ("Custom trace spans", "Time database operations")
    ];

    static string Escape(string text) => WebUtility.HtmlEncode(text);
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    static void Record(int row, string result, string? link = null)
    {
        if (Host.Db.Upsert(Activity, "row" + row, new Observation(result, Now + 900, link), Types.Observation) is HostError error)
            Host.Log.Info(error.Code);
    }

    static string Visitor(AppRequest r) => r.Cookies.TryGetValue("board_visit", out var key) && Token(key) ? key : "";

    static AppResponse? Reserve(string visitor)
    {
        if (!Token(visitor)) return AppResponse.BadRequest("Open the inspector first.");
        var tx = new DbTransactionBuilder();
        var denied = Limit(tx, "lab" + visitor, Now, 20) ?? Limit(tx, "labtotal", Now, 240);
        if (denied != null) return denied;
        return Host.Db.Transaction(tx) switch
        {
            TransactionResponse => null,
            HostError error => Busy(error)
        };
    }

    static AppResponse Panel(AppRequest r)
    {
        var visitor = Visitor(r);
        if (visitor == "")
        {
            if (Host.Crypto.Random(16) is not BytePayload random) return AppResponse.InternalError();
            visitor = Convert.ToHexStringLower(random.Bytes);
        }
        var results = new Dictionary<int, string>();
        string? link = null;
        if (Host.Db.GetMany(Activity, Enumerable.Range(0, Rows.Length).Select(i => "row" + i).ToArray()) is IReadOnlyList<Document?> records)
            foreach (var doc in records)
                if (doc != null && doc.Decode(Types.Observation) is Observation entry && entry.Expires > Now &&
                    int.TryParse(doc.Id.AsSpan(3), out var i))
                {
                    results[i] = entry.Result;
                    if (i == 13) link = entry.Link;
                }

        var session = Host.Auth.Session();
        var signedIn = session is SessionInfo { User: not null };
        var feature = Host.Auth.Feature("regions_preview");
        var preview = feature is FeatureFlag { Enabled: true };
        results[0] = r.Method + " " + r.Path;
        results[1] = Visitor(r) == "" ? "New visit" : "Returning visit";
        results[2] = AppRuntime.Asset("atlas/style.css");
        results[10] = AppRuntime.Tenant?.ExternalId ?? "Shared board";
        results[11] = (session is HostError auth ? auth.Code : signedIn ? "Signed in" : "Guest") +
            (feature is HostError flag ? " · " + flag.Code : preview ? " · preview enabled" : " · preview off");
        results[12] = signedIn ? r.SignOutUrl : r.SignInUrl;
        results[14] = signedIn ? (Host.Db.Get(Private, r.User!.Id) is Document ? "Private attachment saved" : "No attachment") : "Sign-in required";
        results[26] = $"{Menu.Menu[0].Label.En} · {Menu.Permissions[0].Id} · {Menu.Tools[0].Name}";
        results[27] = "Off, no payment account connected";
        results[29] = $"{AppRuntime.Instance?.Calls} calls on this instance";
        results[30] = $"{Host.Db.RecordedSpans} database spans on this instance";
        var html = new StringBuilder(Inspector);
        html.Append("<a href=\"").Append(Escape(results[12])).Append("\">").Append(signedIn ? "Sign out" : "Sign in").Append("</a>");
        if (signedIn)
            html.Append("""<form method="post" enctype="multipart/form-data" action="/regions/upload"><label>Private attachment <input type="file" name="document" accept="text/plain" required></label><button>Attach text</button><a href="/regions/mine">My file</a></form>""");
        if (link != null) html.Append("<a href=\"").Append(Escape(link)).Append("\">Download signed export</a><a href=\"").Append(Escape(link)).Append("&amp;receipt=1\">XML receipt</a>");
        if (preview) html.Append("<p>").Append(ReadBoard().Board.Length).Append(" saved board items</p>");
        html.Append("<dl>");
        for (var i = 0; i < Rows.Length; i++)
        {
            html.Append("<div><dt>").Append(Rows[i].Name).Append("</dt><dd>").Append(Rows[i].Purpose)
                .Append("</dd><dd>").Append(Escape(results.GetValueOrDefault(i, "No recent activity"))).Append("</dd></div>");
        }
        html.Append("</dl></main></body></html>");
        return AppResponse.Html(html.ToString()).WithHeader("Cache-Control", "private, no-store")
            .WithCookie(new ResponseCookie("board_visit",visitor,"/regions",MaxAge:900,HttpOnly:true,SameSite:"Lax"));
    }

    static string Inspector = "";
    static readonly string Template = """
    <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
    <link rel="icon" href="data:,"><title>Under the hood · Regions</title><link rel="stylesheet" href="/atlas/style.css"></head>
    <body><nav><a href="/">TerraScale</a> / <a href="/regions">Regions</a></nav>
    <main class="inside"><h1>Under the hood</h1>
    <p>Archive the current layout, then approve its export or send it back for review.</p>
    <form method="post" action="/regions/inside">
    <label>Find notes <input name="term" value="board" maxlength="60"></label>
    <button name="action" value="archive">Archive and search</button>
    <button name="action" value="later">Review later</button>
    <button name="action" value="reject">Reject export</button>
    <button name="action" value="export">Approve export</button>
    <button name="action" value="cancel">Cancel scheduled export</button>
    <button name="action" value="stamp">Stamp Wall</button>
    <button name="action" value="error">Break a preview</button>
    <button name="action" value="directory">Check regions</button>
    </form>
    <div class="links"><a href="/regions/inside">Refresh results</a><a href="/regions/summary">Board JSON</a>
    <a href="/regions/feed">Get a colour from Wikimedia</a></div>
    """;

    static AppResponse Action(AppRequest r)
    {
        var blocked = Reserve(Visitor(r));
        if (blocked != null) return blocked;
        var term = r.FormField("term").Trim();
        if (term.Length > 60 || term.Any(char.IsControl)) return AppResponse.BadRequest();
        switch (r.FormField("action"))
        {
            case "archive": ArchiveBoard(term); break;
            case "export" or "later" or "reject": Review(r.FormField("action")); break;
            case "cancel": Cancel(); break;
            case "stamp": StampWall(); break;
            case "error": BrokenPreview(); break;
            case "directory": DirectoryCheck(); break;
            default: return AppResponse.BadRequest();
        }
        return AppResponse.Redirect(Lab);
    }
}
