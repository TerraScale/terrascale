using System.Net;
using System.Text;
using System.Text.Json;

static class Pages
{
    const string Head = """
    <!doctype html>
    <html lang="en" data-ts-saved><head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
    <script defer src="/_ts/u.js"></script><link rel="icon" href="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='-53 0 942 942' fill='%232158e8'%3E%3Cpolygon points='150.86 316.94 428.51 161.09 289.69 78.58 428.51 0 834.51 238.36 702.23 316.94 562.1 242.29 291 402.07 150.86 316.94'/%3E%3Cpolygon points='702.1 315.34 693.18 633.62 835.29 556.9 834.12 716.37 418.32 942.25 418.85 788.39 554.89 706.51 557.08 391.84 702.1 315.34'/%3E%3Cpolygon points='418.18 789.47 150.15 631.1 150.54 792.59 .95 713.74 0 242.96 151.69 316.19 151.31 474.77 419.36 625.51 418.18 789.47'/%3E%3C/svg%3E">
    <link rel="stylesheet" href="/atlas/style.css">
    """;
    const string Header = """
    <body><div class="top"><div class="bar"><a class="brand" href="https://terrascale.tech"><svg class="logo" viewBox="0 0 1429.43 345.24" role="img" aria-label="TerraScale"><path d="M450.46,127.06v121.48h-29.32v-121.48h-39.59v-25.13h108.5v25.13h-39.59ZM597.92,224.04v24.51h-62.63l-24.3-14.03v-77.71l24.3-14.03h38.33l24.3,14.03v50.06h-58.23v17.18h58.23ZM539.69,167.28v18.01h29.53v-18.01h-29.53ZM694.05,168.33h-36.02v80.22h-28.7v-104.73h23.67l5.03,8.59,14.87-8.59h21.15v24.51ZM779.72,168.33h-36.02v80.22h-28.7v-104.73h23.67l5.03,8.59,14.87-8.59h21.15v24.51ZM820.77,249.59l-24.3-14.03v-36.23l24.3-14.03h33.93v-16.97h-47.75v-24.51h52.15l24.3,14.03v91.74h-13.82l-14.87-8.59-14.87,8.59h-19.06ZM825.17,207.28v18.22h29.53v-18.22h-29.53ZM916.91,174.19v-59.27l24.3-14.03h52.99l24.3,14.03v27.86h-29.32v-16.76h-42.94v34.98h47.96l24.3,14.03v60.53l-24.3,14.03h-55.09l-24.3-14.03v-27.86h29.32v16.76h45.03v-36.24h-47.96l-24.3-14.03ZM1080.7,168.33v55.71h51.94v24.51h-56.34l-24.3-14.03v-76.66l24.3-14.03h56.34v24.51h-51.94ZM1179.98,249.59l-24.3-14.03v-36.23l24.3-14.03h33.93v-16.97h-47.75v-24.51h52.15l24.3,14.03v91.74h-13.82l-14.87-8.59-14.87,8.59h-19.06ZM1184.38,207.28v18.22h29.53v-18.22h-29.53ZM1298.32,248.55l-24.3-14.03V95.65h28.7v128.39h20.94v24.51h-25.34ZM1429.43,224.04v24.51h-62.63l-24.3-14.03v-77.71l24.3-14.03h38.33l24.3,14.03v50.06h-58.23v17.18h58.23ZM1371.2,167.28v18.01h29.53v-18.01h-29.53Z"/><polygon points="55.27 116.13 157.01 59.02 106.14 28.79 157.01 0 305.76 87.34 257.3 116.13 205.95 88.78 106.62 147.32 55.27 116.13"/><polygon points="257.25 115.54 253.98 232.16 306.05 204.05 305.62 262.48 153.27 345.24 153.47 288.87 203.31 258.87 204.11 143.57 257.25 115.54"/><polygon points="153.22 289.26 55.01 231.23 55.16 290.41 .35 261.52 0 89.02 55.58 115.85 55.44 173.96 153.65 229.19 153.22 289.26"/></svg></a><i>/</i><span class="app">APPNAME</span><nav aria-label="TerraScale demos"><a class="home" href="/" title="TerraScale demos" aria-label="TerraScale demos"><svg class="mark" viewBox="0 0 835.29 942.25" aria-hidden="true"><polygon points="150.86 316.94 428.51 161.09 289.69 78.58 428.51 0 834.51 238.36 702.23 316.94 562.1 242.29 291 402.07 150.86 316.94"/><polygon points="702.1 315.34 693.18 633.62 835.29 556.9 834.12 716.37 418.32 942.25 418.85 788.39 554.89 706.51 557.08 391.84 702.1 315.34"/><polygon points="418.18 789.47 150.15 631.1 150.54 792.59 .95 713.74 0 242.96 151.69 316.19 151.31 474.77 419.36 625.51 418.18 789.47"/></svg></a><a href="/regions">Regions</a><a href="/wall">Wall</a><a href="/radar">Radar</a><a href="/kitchen">Kitchen</a><a href="/chat">Chat</a><a href="/dispatch">Dispatch</a><a href="/todo">Dayleaf</a></nav></div></div>
    <div class="speed" data-mount=""><dl><div title="From opening the page until everything on it was loaded"><dt>Loaded in</dt><dd data-speed="load">–</dd></div><div title="Round trip from this browser to the server, median of 5 requests"><dt>Latency</dt><dd data-speed="latency">–</dd></div><div title="The TerraScale region that answered you"><dt>Server</dt><dd data-speed="server">–</dd></div><div title="Time in database calls of the last measured request"><dt>Database</dt><dd data-speed="db">–</dd></div><div title="Time in WebAssembly of the last measured request, without database calls"><dt>App code</dt><dd data-speed="app">–</dd></div><div title="The longest time from your last write until a region showed it"><dt>Slowest region</dt><dd data-speed="own">–</dd></div></dl></div>
    """;
    public static readonly string Bar = Header.Replace("APPNAME", "Regions").Replace("href=\"/regions\"", "href=\"/regions\" aria-current=\"page\"");
    static readonly string HubBar = Without(Header, "<div title=\"Time in database").Replace("APPNAME", "Demos").Replace("href=\"/\"", "href=\"/\" aria-current=\"page\"");
    public static readonly string Foot = """
    <footer class="base"><div><a href="https://terrascale.tech"><svg class="logo" viewBox="0 0 1429.43 345.24" role="img" aria-label="TerraScale"><path d="M450.46,127.06v121.48h-29.32v-121.48h-39.59v-25.13h108.5v25.13h-39.59ZM597.92,224.04v24.51h-62.63l-24.3-14.03v-77.71l24.3-14.03h38.33l24.3,14.03v50.06h-58.23v17.18h58.23ZM539.69,167.28v18.01h29.53v-18.01h-29.53ZM694.05,168.33h-36.02v80.22h-28.7v-104.73h23.67l5.03,8.59,14.87-8.59h21.15v24.51ZM779.72,168.33h-36.02v80.22h-28.7v-104.73h23.67l5.03,8.59,14.87-8.59h21.15v24.51ZM820.77,249.59l-24.3-14.03v-36.23l24.3-14.03h33.93v-16.97h-47.75v-24.51h52.15l24.3,14.03v91.74h-13.82l-14.87-8.59-14.87,8.59h-19.06ZM825.17,207.28v18.22h29.53v-18.22h-29.53ZM916.91,174.19v-59.27l24.3-14.03h52.99l24.3,14.03v27.86h-29.32v-16.76h-42.94v34.98h47.96l24.3,14.03v60.53l-24.3,14.03h-55.09l-24.3-14.03v-27.86h29.32v16.76h45.03v-36.24h-47.96l-24.3-14.03ZM1080.7,168.33v55.71h51.94v24.51h-56.34l-24.3-14.03v-76.66l24.3-14.03h56.34v24.51h-51.94ZM1179.98,249.59l-24.3-14.03v-36.23l24.3-14.03h33.93v-16.97h-47.75v-24.51h52.15l24.3,14.03v91.74h-13.82l-14.87-8.59-14.87,8.59h-19.06ZM1184.38,207.28v18.22h29.53v-18.22h-29.53ZM1298.32,248.55l-24.3-14.03V95.65h28.7v128.39h20.94v24.51h-25.34ZM1429.43,224.04v24.51h-62.63l-24.3-14.03v-77.71l24.3-14.03h38.33l24.3,14.03v50.06h-58.23v17.18h58.23ZM1371.2,167.28v18.01h29.53v-18.01h-29.53Z"/><polygon points="55.27 116.13 157.01 59.02 106.14 28.79 157.01 0 305.76 87.34 257.3 116.13 205.95 88.78 106.62 147.32 55.27 116.13"/><polygon points="257.25 115.54 253.98 232.16 306.05 204.05 305.62 262.48 153.27 345.24 153.47 288.87 203.31 258.87 204.11 143.57 257.25 115.54"/><polygon points="153.22 289.26 55.01 231.23 55.16 290.41 .35 261.52 0 89.02 55.58 115.85 55.44 173.96 153.65 229.19 153.22 289.26"/></svg></a><p>Built and hosted on TerraScale. App, database, files, queues and realtime in one place.</p><nav aria-label="TerraScale"><a class="start" href="https://terrascale.tech/register">Start building</a><a href="https://terrascale.tech/docs/apps">Docs</a><a href="/regions/inside">Under the hood</a></nav><small>C# · APPSIZE KB · <span data-speed="region">–</span></small></div></footer>
    <script defer src="/atlas/strip.js"></script>
    """.Replace("APPSIZE", Size.Browser);
    public static readonly string InsideBar = Without(Bar, "<div title=\"The longest time");
    static string Without(string text, string start)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        return text.Remove(from, text.IndexOf("</dl>", from, StringComparison.Ordinal) - from);
    }
    static readonly string BoardTop = Head + Size.Preload + """
    <title>Regions · TerraScale demo</title></head>
    """ + Bar + """
    <div id="paint"><main class="board"><div class="tools"><div class="intro"><h1>One board, four views</h1><p>Move a note and see when it lands in each region.</p></div><div class="act"><button class="race">Write in all four at once</button><output></output></div></div><div class="grid">
    """;
    static readonly string BoardEnd = """
    </div><footer>Public edits expire after 15 minutes.</footer></main></div><div id="app"></div>
    """ + Foot + """
    <script type="application/json" id="seed">SEED</script>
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
            notes.Append($"<div class=\"note c{color}\" style=\"--x:{x};--y:{y}\"><button class=\"grab\" tabindex=\"-1\" disabled></button><button class=\"color\" tabindex=\"-1\" disabled></button><textarea rows=\"2\" readonly placeholder=\"Write a note…\">{WebUtility.HtmlEncode(note?.Text)}</textarea><span class=\"mini\">{WebUtility.HtmlEncode(note?.Text)}</span></div>");
        }

        var level = board.FirstOrDefault(row => row.Index == 4)?.X ?? 0;
        var page = new StringBuilder(BoardTop);
        foreach (var name in Names)
        {
            page.Append($"<section class=\"{(name == Names[3] ? "focus" : "thumb")} wait\"><header><h2>{name}</h2><span class=\"offline\">Connecting…</span><small class=\"arrival\"><b></b></small></header><div class=\"paper\">{notes}<em>Opening the live stream…</em></div><label style=\"--v:{level}\">Shared slider<input type=\"range\" min=\"0\" max=\"100\" value=\"{level}\" tabindex=\"-1\" disabled><b>{level}%</b></label><output></output></section>");
        }

        return page.Append(BoardEnd.Replace("SEED", JsonSerializer.Serialize(new Snapshot(board), BoardJson.Default.Snapshot))).ToString();
    }

    public static readonly string Home = Head + """
    <title>TerraScale demos</title></head>
    """ + HubBar + """
    <main class="hub">
    <h1>Live app demos</h1>
    <p>Explore WebAssembly apps running on TerraScale. Open any demo to try it.</p>
    <a class="feature" href="/radar">
    <div><code>Rust</code><h2>Earthquake radar</h2>
    <p>Explore seismic activity around the world. Search by location or play the timeline to see where earthquakes struck.</p>
    <span>Open Radar ↗</span></div>
    <img src="/atlas/previews/radar.webp" width="696" height="350" alt="Earthquake epicentres on a world map">
    </a>
    <div class="gallery">
    <a href="/regions">
    <img src="/atlas/previews/regions.webp" loading="lazy" alt="">
    <div><code>C# · NetWasm.UI</code><h2>Regions</h2><p>Move a note and compare arrival times across four views of the same board.</p></div>
    </a>
    <a href="/dispatch">
    <img src="/atlas/previews/dispatch.webp" loading="lazy" alt="">
    <div><code>Blood</code><h2>Dispatch</h2><p>Track couriers across São Paulo as orders move from the kitchen to the doorstep.</p></div>
    </a>
    <a href="/wall">
    <img src="/atlas/previews/wall.webp" loading="lazy" alt="">
    <div><code>Go</code><h2>Wall</h2><p>Paint a shared pixel canvas and rewind the last ten minutes of changes.</p></div>
    </a>
    <a href="/kitchen">
    <img src="/atlas/previews/kitchen.webp" loading="lazy" alt="">
    <div><code>Blood</code><h2>Kitchen</h2><p>Send orders to a vampire diner and follow each ticket from stove to table.</p></div>
    </a>
    <a href="/chat">
    <img src="/atlas/previews/chat.webp" loading="lazy" alt="">
    <div><code>Blood</code><h2>Chat</h2><p>Share messages, photos and voice notes, or join a live voice conversation.</p></div>
    </a>
    <a href="/todo">
    <img src="/atlas/previews/todo.webp" loading="lazy" alt="">
    <div><code>Blood</code><h2>Dayleaf</h2><p>Create a private task list and keep it in sync across your devices.</p></div>
    </a>
    </div></main>
    """ + Foot + "</body></html>";
}
