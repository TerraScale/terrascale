using System.Text.Json;
using NetWasm.UI.Reactive;
using System.Runtime.InteropServices.JavaScript;
using NetWasm.UI;
using NetWasm.UI.Browser;

namespace Atlas;

public static class Web
{
    [JSImport("socket","platform")] public static extern JSObject Socket(string url);
    [JSImport("request","platform")] public static extern Task<JSObject> Request(string url,string body);
    [JSImport("header","platform")] public static extern string Header(JSObject response,string name);
    [JSImport("status","platform")] public static extern int Status(JSObject response);
    [JSImport("text","platform")] public static extern Task<string> Text(JSObject response);
    [JSImport("reader","platform")] public static extern JSObject Reader(JSObject response);
    [JSImport("read","platform")] public static extern Task<string> Read(JSObject stream);
    [JSImport("now","platform")] public static extern double Now();
    [JSImport("uuid","platform")] public static extern string Uuid();
    [JSImport("seed","platform")] public static extern string Seed();
    [JSImport("arrive","platform")] public static extern void Arrive(int source,int target,int item,int ms);
    [JSImport("swap","platform")] public static extern void Swap();
}

public static class Program
{
    public static readonly Pane[] Panes = [new(0,"São Paulo","gru"), new(1,"Frankfurt","fra"), new(2,"San Jose","sjc"), new(3,"Closest to you","")];
    public static readonly Signal<string> Result = new("");
    public static readonly Signal<int> Focus = new(3);
    public static readonly Dictionary<string,(double Time,int Source)> Writes = new();
    public static readonly Signal<int> Pending = new(0);
    static int racePending;
    static readonly HashSet<string> Previous = new();
    static readonly Dictionary<string,int> Race = new();
    public static string Visitor = "";
    public static string Id() => Web.Uuid().Replace("-", "");

    static JSObject? notifications;
    public static string Template = "";
    public static string Origin = "";

    [JSExport("start")]
    public static void Start(string template,string origin)
    {
        Template = template;
        Origin = origin;
        Visitor = Id();
        var seed = JsonSerializer.Deserialize(Web.Seed(), BoardJson.Default.Snapshot);
        if (seed != null) foreach (var p in Panes) p.Apply(seed.Board,true);
        NetWasmApp.CreateBuilder().Build().Mount<Board>("#app");
        foreach (var p in Panes) _ = p.Connect();
        if (Template != Origin) notifications = Web.Socket("/regions/notifications");
    }

    public static void SendAll()
    {
        if (Panes.Any(p => !p.Online.Value))
        {
            Result.Value = "Wait for all four streams to connect.";
            return;
        }
        if (racePending != 0 || Panes.Any(p => p.SliderBusy)) return;
        Race.Clear();
        Previous.Clear();
        foreach (var p in Panes) Previous.Add(p.SliderToken);
        racePending = Panes.Length;
        Pending.Value += racePending;
        Result.Value = "Waiting for the four streams to agree…";
        foreach (var p in Panes)
        {
            var token = Id();
            Race[token] = p.Index;
            _ = RaceWrite(p,token);
        }
    }

    static async Task RaceWrite(Pane pane,string token)
    {
        var saved = await pane.Send(4,(pane.Index+1)*20,0,0,"",token);
        Pending.Value--;
        racePending--;
        if (!saved && Race.ContainsKey(token))
        {
            Race.Clear();
            Result.Value = "Some writes failed. Try again.";
        }
        Check();
    }

    public static void Open(int index)
    {
        Web.Swap();
        Focus.Value = index;
    }

    public static void ManualSlider()
    {
        Race.Clear();
        Result.Value = "";
    }

    public static void Check()
    {
        if (Race.Count == 0) return;
        var token = Panes[0].SliderToken;
        if (racePending == 0 && token == "" && Panes.All(p => p.Online.Value && p.SliderToken == "") && !Previous.Contains(""))
        {
            ManualSlider();
            return;
        }
        if (racePending != 0 || Previous.Contains(token) || Panes.Any(p => !p.Online.Value || p.SliderToken != token))
            Result.Value = "Waiting for the four streams to agree…";
        else if (Race.TryGetValue(token, out var i))
        {
            Previous.Clear();
            Result.Value = $"All streams agree · {Panes[i].Name.Value} won at {Panes[0].Level.Value}%";
        }
        else Result.Value = "All streams agree on a different edit.";
    }
}

public sealed class Note(int index)
{
    public int Index = index;
    public readonly Signal<string> Text = new("");
    public readonly Signal<int> X = new(index%2*94+3), Y = new(index/2*94+3), Color = new(index);
    public readonly Signal<bool> Held = new(false);
    public string Token = "";
    public bool Busy, Changed;
    public string Style => $"--x:{X.Value};--y:{Y.Value}";
    public string Look => "note c" + Color.Value + (Held.Value ? " held" : "");
}

public sealed class Pane(int index,string name,string code)
{
    public int Index = index;
    public readonly Signal<string> Name = new(name), Region = new("Connecting…"), From = new(""), Arrival = new(""), State = new("Opening the live stream…"), Error = new(""), Pulse = new("");
    public readonly Signal<bool> Online = new(false);
    public readonly Signal<int> Level = new(0);
    public string View => (Program.Focus.Value == Index ? "focus" : "thumb") + (Online.Value ? "" : Region.Value == "Offline" ? " down" : " wait");
    public string Fill => $"--v:{Level.Value}";
    public readonly Note[] Notes = [new(0),new(1),new(2),new(3)];
    public string SliderToken = "";
    public bool SliderBusy => sliderBusy;
    bool sliderBusy, sliderChanged;
    const int LiveGapMs = 150;
    string Host => code == "" ? Program.Origin : Program.Template.Replace("{region}",code);
    const string Header = "X-TerraScale-Region";

    async Task Discover()
    {
        try
        {
            using var r = await Web.Request("/regions/discover","");
            if (Web.Status(r) != 200) return;
            foreach (var part in (await Web.Text(r)).Split(','))
            {
                var id = part.Trim().ToLowerInvariant();
                if (id.Length is >= 3 and <= 12 && id.All(char.IsAsciiLetterOrDigit) && id is not ("gru" or "fra" or "sjc"))
                {
                    code = id;
                    Name.Value = id.ToUpperInvariant();
                    break;
                }
            }
        }
        catch {}
    }

    public async Task Connect()
    {
        if (Program.Template == Program.Origin) Name.Value = $"Local view {Index + 1}";
        else if (Index == 3) await Discover();
        while (true)
        {
            try
            {
                using var r = await Web.Request(Host+"/regions/live","");
                var region = Web.Header(r,Header);
                if (Web.Status(r) == 200 && region != "")
                {
                    using var reader = Web.Reader(r);
                    var buffer = "";
                    while (true)
                    {
                        var chunk = await Web.Read(reader);
                        if (chunk == "") break;
                        buffer += chunk;
                        int end;
                        while ((end = buffer.IndexOf('\n')) >= 0)
                        {
                            var line = buffer[..end];
                            buffer = buffer[(end+1)..];
                            const string prefix = "data: signals ";
                            if (!line.StartsWith(prefix,StringComparison.Ordinal)) continue;
                            var snapshot = JsonSerializer.Deserialize(line[prefix.Length..], BoardJson.Default.Snapshot);
                            if (snapshot?.Board == null) continue;
                            var reconnect = !Online.Value;
                            Region.Value = region.ToUpperInvariant();
                            State.Value = "";
                            Online.Value = true;
                            Apply(snapshot.Board,reconnect);
                        }
                    }
                }
            }
            catch {}
            Online.Value = false;
            From.Value = Arrival.Value = "";
            Region.Value = "Offline";
            State.Value = "No connection. Trying again…";
            Program.Check();
            await Task.Delay(1800);
        }
    }

    BoardNote[] latest = [];
    public void Apply(BoardNote[] board, bool restore = false, int rollback = -1)
    {
        latest = board;
        for (var i = 0; i <= 4; i++)
        {
            if (rollback >= 0 && rollback != i) continue;
            var row = board.FirstOrDefault(item => item.Index == i);
            var token = row?.Token ?? "";
            var changed = token != (i == 4 ? SliderToken : Notes[i].Token);
            if (!changed && !restore && rollback != i) continue;
            if (changed && row != null && rollback < 0) Time(token,i);
            if (i == 4)
            {
                if (sliderBusy) continue;
                SliderToken = token;
                Level.Value = row?.X ?? 0;
            }
            else
            {
                var n = Notes[i];
                if (n.Busy) continue;
                n.Token = token;
                n.X.Value = row?.X ?? i%2*94+3;
                n.Y.Value = row?.Y ?? i/2*94+3;
                n.Color.Value = row?.Color ?? i;
                n.Text.Value = row?.Text ?? "";
            }
        }
        Program.Check();
    }

    string timed = "";
    void Time(string token,int item)
    {
        if (!Program.Writes.TryGetValue(token,out var write))
        {
            From.Value = "";
            Arrival.Value = "";
            return;
        }
        if (timed == token) return;
        timed = token;
        var ms = (int)Math.Round(Web.Now()-write.Time);
        From.Value = $"From {Program.Panes[write.Source].Name.Value} · ";
        Arrival.Value = $"{ms} ms";
        Pulse.Value = Pulse.Value == "ping" ? "pong" : "ping";
        Duration.Value = $"animation-duration:{Math.Clamp(ms,180,450)}ms";
        Web.Arrive(write.Source,Index,item,ms);
    }

    public readonly Signal<string> Duration = new("");
    public async void Save(Note n)
    {
        n.Changed = true;
        if (n.Busy) return;
        n.Busy = true;
        Program.Pending.Value++;
        bool saved = false;
        var before = latest;
        while (n.Changed)
        {
            n.Changed = false;
            before = latest;
            var sent = Send(n.Index,n.X.Value,n.Y.Value,n.Color.Value,n.Text.Value,Program.Id());
            await Task.Delay(LiveGapMs);
            saved = await sent;
        }
        n.Busy = false;
        Program.Pending.Value--;
        if (!saved) Apply(latest,rollback: n.Index);
        else if (latest != before) Apply(latest);
    }

    public async void SaveSlider(int level)
    {
        Level.Value = level;
        sliderChanged = true;
        if (sliderBusy) return;
        sliderBusy = true;
        Program.Pending.Value++;
        bool saved = false;
        var before = latest;
        while (sliderChanged)
        {
            sliderChanged = false;
            before = latest;
            var sent = Send(4,Level.Value,0,0,"",Program.Id());
            await Task.Delay(LiveGapMs);
            saved = await sent;
        }
        sliderBusy = false;
        Program.Pending.Value--;
        if (!saved) Apply(latest,rollback: 4);
        else if (latest != before) Apply(latest);
    }

    public async Task<bool> Send(int i,int x,int y,int color,string text,string token,int attempt = 0)
    {
        Error.Value = "";
        if (attempt == 0)
        {
            if (Program.Writes.Count >= 512) Program.Writes.Remove(Program.Writes.Keys.First());
            Program.Writes[token] = (Web.Now(),Index);
        }
        try
        {
            using var r = await Web.Request(Host+"/regions/write",JsonSerializer.Serialize(new Edit(Program.Visitor,token,i,x,y,color,text), BoardJson.Default.Edit));
            var region = Web.Header(r,Header);
            if (Web.Status(r) == 503 && attempt < 4)
            {
                await Task.Delay(150);
                return await Send(i,x,y,color,text,token,attempt+1);
            }
            if (Web.Status(r) != 200)
            {
                Error.Value = Web.Status(r) == 429 ? "Limit reached. Try next minute." : "Edit failed. Try again.";
                return false;
            }
            else if (region.ToUpperInvariant() != Region.Value) Error.Value = "Write answered by " + (region == "" ? "unknown region" : region);
        }
        catch { Error.Value = "Write unavailable"; return false; }
        return true;
    }
}
