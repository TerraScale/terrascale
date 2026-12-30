using System.Net;
using System.Text;

static class Pages
{
    const string Head = """
    <!doctype html>
    <html lang="en"><head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width,initial-scale=1">
    <link rel="icon" href="data:,">
    <link rel="stylesheet" href="/atlas/style.css">
    """;
    static readonly string BoardTop = Head + Size.Preload + """
    <title>Regions · TerraScale</title></head>
    <body>
    <nav><a href="/"><strong>TerraScale</strong></a> / Regions <small>C# · NetWasm.UI ·&nbsp;
    """ + Size.Browser + """
     KB</small><a href="/wall">Wall</a><a href="/radar">Radar</a><a href="/kitchen">Kitchen</a></nav>
    <div id="paint"><main><div class="tools"><div><h1>One board, four views</h1><p>Edit a note or move the slider to time its arrival in each region.</p></div><div><button class="race">Write in all four at once</button><output></output></div></div><div class="grid">
    """;
    const string BoardEnd = """
    </div><footer>Elapsed time runs from your write to each live update. Public edits expire after 15 minutes.</footer></main></div><div id="app"></div><aside><a href="/regions/inside">Under the hood</a></aside>
    <script type="module" src="/atlas/start.mjs"></script></body></html>
    """;
    static readonly string[] Names = ["São Paulo", "Frankfurt", "San Jose", "Closest to you"];

    public static string Board(BoardNote[] board)
    {
        var notes = new StringBuilder();
        for (var i = 0; i < 4; i++)
        {
            var note = board.FirstOrDefault(row => row.Index == i);
            var (x, y, color) = note is null ? (i % 2 * 94 + 3, i / 2 * 94 + 3, i) : (note.X, note.Y, note.Color);
            notes.Append($"<div class=\"note c{color}\" style=\"left:{x}%;top:{y}%;transform:translate(-{x}%,-{y}%)\"><button class=\"grab\" tabindex=\"-1\">⠿</button><button class=\"color\" tabindex=\"-1\">◐</button><textarea rows=\"2\" readonly placeholder=\"Write a note…\">{WebUtility.HtmlEncode(note?.Text)}</textarea></div>");
        }

        var level = board.FirstOrDefault(row => row.Index == 4)?.X ?? 0;
        var page = new StringBuilder(BoardTop);
        foreach (var name in Names)
        {
            page.Append($"<section><header><h2>{name}</h2><span class=\"offline\">Connecting…</span><small></small></header><div class=\"paper\">{notes}</div><label>Shared slider<input type=\"range\" min=\"0\" max=\"100\" value=\"{level}\" tabindex=\"-1\"><b>{level}%</b></label><output></output></section>");
        }

        return page.Append(BoardEnd).ToString();
    }

    public const string Home = Head + """
    <title>Live demos · TerraScale</title></head>
    <body><nav><strong>TerraScale</strong> / Live demos</nav>
    <main class="hub">
    <h1>Wasm apps on TerraScale</h1>
    <p>Open a demo to try it with everyone else on the page.</p>
    <div class="grid">
    <a href="/regions"><figure class="views"><i></i><i></i><i></i><i></i></figure>
    <h2>Regions <small>C# · NetWasm.UI</small></h2><p>Move a note and time its journey between regions.</p><p>Each view listens to its own regional server.</p></a>
    <a href="/wall"><figure class="pixels"><i></i></figure>
    <h2>Wall <small>Go</small></h2><p>Paint a pixel on a shared canvas.</p><p>Everyone paints on the same live wall.</p></a>
    <a href="/radar"><figure class="radar"><i></i><i></i><i></i></figure>
    <h2>Radar <small>Rust</small></h2><p>Explore recent earthquakes around the world.</p><p>Search real seismic records by location.</p></a>
    <a href="/kitchen"><figure class="diner"><i></i></figure>
    <h2>Kitchen <small>Blood</small></h2><p>Place an order at a vampire diner.</p><p>Multi-tenant kitchens keep each diner’s tickets separate.</p></a>
    </div></main></body></html>
    """;
}
