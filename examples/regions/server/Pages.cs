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
    public const string Board = Head + """
    <title>Regions · TerraScale</title></head>
    <body>
    <nav><a href="/"><strong>TerraScale</strong></a> / Regions <small>C# · NetWasm.UI ·&nbsp;
    """ + Size.Browser + """
     KB</small><a href="/wall">Wall</a><a href="/radar">Radar</a><a href="/kitchen">Kitchen</a></nav>
    <div id="app"></div>
    <script type="module" src="/atlas/start.mjs"></script></body></html>
    """;
    public const string Home = Head + """
    <title>Live demos · TerraScale</title></head>
    <body><nav><strong>TerraScale</strong> / Live demos</nav>
    <main class="hub">
    <h1>Wasm apps on TerraScale</h1>
    <p>Open a demo to try it with everyone else on the page.</p>
    <div class="grid">
    <a href="/regions"><figure class="views"><i></i><i></i><i></i><i></i></figure>
    <h2>Regions <small>C# · NetWasm.UI</small></h2><p>Move a note and time its journey between regions.</p></a>
    <a href="/wall"><figure class="pixels"><i></i></figure>
    <h2>Wall <small>Go</small></h2><p>Paint a pixel on a shared canvas.</p></a>
    <a href="/radar"><figure class="radar"><i></i><i></i><i></i></figure>
    <h2>Radar <small>Rust</small></h2><p>Explore recent earthquakes around the world.</p></a>
    <a href="/kitchen"><figure class="diner"><i></i></figure>
    <h2>Kitchen <small>Blood</small></h2><p>Place an order at a vampire diner.</p></a>
    </div></main></body></html>
    """;
}
