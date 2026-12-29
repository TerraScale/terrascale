using NetWasm.UI.Reactive;
using System.Runtime.InteropServices.JavaScript;
using NetWasm.UI;
using NetWasm.UI.Browser;

namespace Atlas;

public static class Web
{
    [JSImport("request","platform")] public static extern Task<JSObject> Request(string url,string body);
    [JSImport("header","platform")] public static extern string Header(JSObject response,string name);
    [JSImport("status","platform")] public static extern int Status(JSObject response);
    [JSImport("text","platform")] public static extern Task<string> Text(JSObject response);
    [JSImport("reader","platform")] public static extern JSObject Reader(JSObject response);
    [JSImport("read","platform")] public static extern Task<string> Read(JSObject stream);
    [JSImport("now","platform")] public static extern double Now();
    [JSImport("uuid","platform")] public static extern string Uuid();
}

public static class Program
{
    public static readonly Pane[] Panes = [new(0,"São Paulo","gru"), new(1,"Frankfurt","fra"), new(2,"San Jose","sjc"), new(3,"Closest to you","")];
    public static readonly Signal<string> Result = new("");
    public static readonly Dictionary<string,(double Time,int Source)> Writes = new();
    static readonly Dictionary<string,int> Race = new();
    public static string Visitor = "";
    public static string Id() => Web.Uuid().Replace("-", "");

    public static string Template = "";
    public static string Origin = "";

    [JSExport("start")]
    public static void Start(string template,string origin)
    {
        Template = template;
        Origin = origin;
        Visitor = Id();
        NetWasmApp.CreateBuilder().Build().Mount<Board>("#app");
        foreach (var p in Panes) _ = p.Connect();
    }

    public static void SendAll()
    {
        if (Panes.Any(p => !p.Online.Value))
        {
            Result.Value = "Wait for all four streams to connect.";
            return;
        }
        Race.Clear();
        Result.Value = "Waiting for the four streams to agree…";
        foreach (var p in Panes)
        {
            var token = Id();
            Race[token] = p.Index;
            p.SliderLast = token;
            _ = p.Send(4, (p.Index+1)*20, 0, 0, "", token);
        }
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
        if (Panes.Any(p => !p.Online.Value || p.SliderToken != token))
            Result.Value = "Waiting for the four streams to agree…";
        else if (Race.TryGetValue(token, out var i))
            Result.Value = $"All streams agree · {Panes[i].Name.Value} won at {Panes[0].Level.Value}%";
        else Result.Value = "All streams agree on a different edit.";
    }
}

public sealed class Note(int index)
{
    public int Index = index;
    public readonly Signal<string> Text = new("");
    public readonly Signal<int> X = new(index%2*94+3), Y = new(index/2*94+3), Color = new(index);
    public string Token = "", Last = "";
    public bool Busy, Changed;
    public string Style => $"left:{X.Value}%;top:{Y.Value}%;transform:translate(-{X.Value}%,-{Y.Value}%)";
}

public sealed class Pane(int index,string name,string code)
{
    public int Index = index;
    public readonly Signal<string> Name = new(name), Region = new("Connecting…"), Arrival = new(""), Error = new(""), Pulse = new("");
    public readonly Signal<bool> Online = new(false);
    public readonly Signal<int> Level = new(0);
    public readonly Note[] Notes = [new(0),new(1),new(2),new(3)];
    public string SliderToken = "", SliderLast = "";
    bool sliderBusy, sliderChanged;
    const int LiveGapMs = 400;
    string Host => code == "" ? Program.Origin : Program.Template.Replace("{region}",code);
    const string Header = "X-TerraScale-Region";

    async Task Discover()
    {
        try
        {
            using var r = await Web.Request("/regions/discover","");
            foreach (var part in (await Web.Text(r)).Split(','))
            {
                var id = part;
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
        if (Index == 3) await Discover();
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
                            const string prefix = "data: signals {\"board\":\"";
                            if (!line.StartsWith(prefix,StringComparison.Ordinal)) continue;
                            Region.Value = region.ToUpperInvariant();
                            Online.Value = true;
                            Apply(line[prefix.Length..].Split('"')[0]);
                        }
                    }
                }
            }
            catch {}
            Online.Value = false;
            Region.Value = "Offline";
            Program.Check();
            await Task.Delay(1800);
        }
    }

    string latest = "";
    void Apply(string board, bool restore = false)
    {
        latest = board;
        var seen = new bool[5];
        foreach (var row in board.Split(';'))
        {
            if (row == "") continue;
            var parts = row.Split(',');
            var i = int.Parse(parts[1]);
            seen[i] = true;
            if (!restore && (i == 4 ? SliderToken : Notes[i].Token) == parts[0]) continue;
            if (!restore && (i == 4 ? sliderBusy : Notes[i].Busy) || Program.Writes.TryGetValue(parts[0],out var own) && own.Source == Index && parts[0] != (i == 4 ? SliderLast : Notes[i].Last))
            {
                Time(parts[0]);
                continue;
            }
            if (i == 4)
            {
                SliderToken = parts[0];
                Level.Value = int.Parse(parts[2]);
            }
            else
            {
                var n = Notes[i];
                n.Token = parts[0];
                n.X.Value = int.Parse(parts[2]);
                n.Y.Value = int.Parse(parts[3]);
                n.Color.Value = int.Parse(parts[4]);
                n.Text.Value = Uri.UnescapeDataString(parts[5]);
            }
            if (restore) continue;
            Time(parts[0]);
        }
        for (int i=0;i<4;i++) if (!seen[i] && (restore || !Notes[i].Busy && Notes[i].Token != ""))
        {
            Notes[i].X.Value = i%2*94+3;
            Notes[i].Y.Value = i/2*94+3;
            Notes[i].Color.Value = i;
            Notes[i].Text.Value = "";
            Notes[i].Token = "";
        }
        if (!seen[4] && (restore || !sliderBusy)) { SliderToken = ""; Level.Value = 0; }
        Program.Check();
    }

    string timed = "";
    void Time(string token)
    {
        if (!Program.Writes.TryGetValue(token,out var write))
        {
            Arrival.Value = "";
            return;
        }
        if (timed == token) return;
        timed = token;
        var ms = (int)Math.Round(Web.Now()-write.Time);
        Arrival.Value = $"From {Program.Panes[write.Source].Name.Value} · {ms} ms";
        Pulse.Value = Pulse.Value == "ping" ? "pong" : "ping";
        Duration.Value = $"animation-duration:{ms}ms";
    }

    public readonly Signal<string> Duration = new("");
    public async void Save(Note n)
    {
        n.Changed = true;
        if (n.Busy) return;
        n.Busy = true;
        while (n.Changed)
        {
            n.Changed = false;
            n.Last = Program.Id();
            var sent = Send(n.Index,n.X.Value,n.Y.Value,n.Color.Value,n.Text.Value,n.Last);
            await Task.Delay(LiveGapMs);
            await sent;
        }
        n.Busy = false;
        Apply(latest);
    }

    public async void SaveSlider(int level)
    {
        Level.Value = level;
        sliderChanged = true;
        if (sliderBusy) return;
        sliderBusy = true;
        while (sliderChanged)
        {
            sliderChanged = false;
            SliderLast = Program.Id();
            var sent = Send(4,Level.Value,0,0,"",SliderLast);
            await Task.Delay(LiveGapMs);
            await sent;
        }
        sliderBusy = false;
        Apply(latest);
    }

    public async Task Send(int i,int x,int y,int color,string text,string token,int attempt = 0)
    {
        Error.Value = "";
        if (Program.Writes.Count >= 512) Program.Writes.Remove(Program.Writes.Keys.First());
        if (attempt == 0) Program.Writes[token] = (Web.Now(),Index);
        try
        {
            using var r = await Web.Request(Host+"/regions/write",$"{Program.Visitor},{token},{i},{x},{y},{color},{Uri.EscapeDataString(text)}");
            var region = Web.Header(r,Header);
            if (Web.Status(r) == 503 && attempt < 4)
            {
                await Task.Delay(150);
                await Send(i,x,y,color,text,token,attempt+1);
                return;
            }
            if (Web.Status(r) != 200)
            {
                Apply(latest,true);
                Error.Value = Web.Status(r) == 429 ? "Limit reached. Try next minute." : "Edit failed. Try again.";
            }
            else if (region.ToUpperInvariant() != Region.Value) Error.Value = "Write answered by " + (region == "" ? "unknown region" : region);
        }
        catch { Apply(latest,true); Error.Value = "Write unavailable"; }
    }
}
