using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Guest;
using TerraScale.Guest.Wire;

public sealed record Label(string En, [property:JsonPropertyName("pt-BR")] string Pt);
public sealed record MenuItem(string Id, string Path, Label Label);
public sealed record Permission(string Id, Label Label);
public sealed record TextField(string Type, int MaxLength);
public sealed record Fields(TextField Text);
public sealed record ToolSchema(string Type, Fields Properties, string[] Required);
public sealed record ToolItem(string Name, string Export, string Permission, Label Description, ToolSchema Input);
public sealed record Description(MenuItem[] Menu, Permission[] Permissions, ToolItem[] Tools);

public static partial class App
{
    static readonly Description Menu = new(
        [new("regions","/regions",new("Regions","Regiões"))],
        [new("write",new("Write a note","Escrever uma nota"))],
        [new("put_note","handle_tool","write",new("Put a note","Adicionar uma nota"),
            new("object",new(new("string",60)),["text"]))]);

    public static int Describe() => AppRuntime.RunDescribeManifest(Menu,Types.Description);

    public static int Tool() => AppRuntime.RunTool(Types.NoteInput, Types.NoteResult, input =>
    {
        if (input.Text is not { Length: > 0 and <= 60 } || input.Text.Any(char.IsControl))
            return new NoteResult(false,"Invalid note");
        if (Reserve("toolvisitor") is AppResponse refusal) return new NoteResult(false,refusal.Status.ToString());
        if (Host.Crypto.Random(12) is not BytePayload random) return new NoteResult(false,"Random ID unavailable");
        var note = new BoardNote(Convert.ToHexStringLower(random.Bytes),0,3,3,0,input.Text,Now+900);
        if (Host.Db.Upsert(Board,"note0",note,BoardJson.Default.BoardNote) is HostError failure)
            return new NoteResult(false,failure.Code);
        if (Apps.PurgeCache(["board"],[]) is HostError error) Host.Log.Info(error.Code);
        return new NoteResult(true,"Saved");
    });

    static void StampWall()
    {
        var apps = Apps.Registry() switch
        {
            HostRawOk r => GuestJson.GetElement(r.Result,"apps").GetArrayLength() + " registered apps",
            HostError e => e.Code
        };
        var note = ReadBoard().Board.FirstOrDefault(n => n.Index < 4);
        var stamp = new Stamp(1+(note?.X ?? 50),1+(note?.Y ?? 50)*77/100,note?.Color ?? 1);
        var result = Apps.Call("wall","handle_tool",stamp,Types.Stamp) switch
        {
            HostRawOk response => GuestJson.GetInt32(GuestJson.GetElement(response.Result,"result"),"cells") + " cells stamped",
            HostError error => "Wall unavailable · " + error.Code
        };
        Record(25,apps + " · " + result);
    }

    public static int Start() => AppRuntime.RunStart(instance =>
    {
        Inspector = Template;
        Host.Db.TraceOperations = true;
        return BackgroundOk.Value;
    });

    public static int Stop() => AppRuntime.RunStop(reason =>
    {
        var result = Host.Log.Info("Regions instance stopped after " + Host.Db.RecordedSpans + " database spans");
        Inspector = "";
        return result is HostError e ? new BackgroundFailure(e.Code) : BackgroundOk.Value;
    });

    public static int Connect() => AppRuntime.RunSocketConnect(r =>
    {
        if (r.Path != "/regions/notifications") return AppResponse.NotFound();
        Record(23,"Connected to export notifications");
        return new SocketBuilder().Room("regions").Build();
    });

    public static int Message() => AppRuntime.RunSocketMessage(message =>
        message.Text == "status" ? new SocketResponse().Send("Watching exports") : new SocketResponse().Close(1008,"Unknown message"));

    public static int Disconnect() => AppRuntime.RunSocketClose(_ => new SocketResponse().Leave("regions"));

    static void BrokenPreview()
    {
        try
        {
            Telemetry.Span("board.preview", () => JsonSerializer.Deserialize("invalid preview",BoardJson.Default.Snapshot));
        }
        catch (JsonException failure)
        {
            var captured = Telemetry.Capture(failure);
            var metric = Telemetry.Metric("regions.preview.failed",1);
            var logged = Host.Log.Info("Invalid preview rejected");
            var sent = Telemetry.Event("regions.preview.rejected");
            Record(28,captured is HostRawOk && metric is HostRawOk && logged is LogWriteStatus { Accepted:true } && sent is HostRawOk
                ? "Preview rejected · error, log, event and metric sent" : "Telemetry incomplete");
        }
    }

    static void DirectoryCheck()
    {
        if (Host.Secrets.Get("REGIONS_AGENT") is not SecretValue { Value.Length: > 0 })
        {
            Record(19,"Missing directory client label");
            return;
        }
        var request = new FetchRequest("https://terrascale.tech/regions").WithTimeoutMs(3000)
            .WithClientCertificate(Certificate).WithSecretHeader("User-Agent","{{REGIONS_AGENT}}");
        Record(19,Host.HttpFetch.Send(request) switch
        {
            FetchResponse response => $"Directory HTTP {response.Status} · {response.Body.Length} bytes",
            HostError error => "Client label loaded · " + error.Code
        });
    }

    static AppResponse Feed(AppRequest r)
    {
        if (Reserve(Visitor(r)) is AppResponse blocked) return blocked;
        Record(20,"Requested a live colour from Wikimedia");
        return new ProxyBuilder("https://stream.wikimedia.org/v2/stream/recentchange")
            .SecretHeader("User-Agent","{{REGIONS_AGENT}}").IdleTimeoutMs(5000).Transform("transform").Build();
    }

    public static int Transform() => AppRuntime.RunProxyTransform(e =>
    {
        if (Host.Crypto.Hash("sha256",Encoding.UTF8.GetBytes(e.Data)) is not BytePayload bytes)
            return new ProxyTransformResponse().Done();
        var color = bytes.Bytes[0] % 4;
        Record(20,"Wikimedia suggested colour " + color);
        return new ProxyTransformResponse().Emit(color.ToString(),"color").Done();
    });

    public static int BeforeUpload() => AppRuntime.RunBeforeUpload(r => r.RequireUser(user =>
        Reserve(Visitor(r)) ?? AppResponse.Text("")));

    static AppResponse Upload(AppRequest r) => r.RequireUser(user =>
    {
        if (r.Uploads.Count != 1) return AppResponse.BadRequest();
        var upload = r.Uploads[0];
        if (upload.SizeBytes is <= 0 or > 262144 ||
            !string.Equals(upload.ContentType, "text/plain", StringComparison.OrdinalIgnoreCase))
            return AppResponse.BadRequest("Attach a plain text file up to 256 KB.");
        AppResponse? rejection = Files.Get(upload.Key) switch
        {
            HostError error => Busy(error),
            FileDownload file => ValidText(file.Body) ? null : AppResponse.BadRequest("Attach a plain text file up to 256 KB.")
        };
        if (rejection != null) return rejection;
        if (Host.Db.Upsert(Private,user.Id,new Attachment(upload.Key,Now+900),Types.Attachment) is HostError failure)
            return Busy(failure);
        return AppResponse.Redirect(Lab);
    });

    static bool ValidText(byte[] bytes)
    {
        try
        {
            var text = new UTF8Encoding(false,true).GetString(bytes);
            return text.All(c => !char.IsControl(c) || c == '\n' || c == '\r' || c == '\t');
        }
        catch (DecoderFallbackException) { return false; }
    }

    readonly union AttachmentResult(Attachment, NotFound, HostError);

    static AttachmentResult FindAttachment(string userId) => Host.Db.Get(Private, userId) switch
    {
        NotFound missing => missing,
        HostError error => error,
        Document item => item.Decode(Types.Attachment) switch
        {
            HostError error => error,
            Attachment attachment => attachment.Expires > Now ? attachment : NotFound.Value
        }
    };

    static AppResponse Mine(AppRequest r) => r.RequireUser(user => FindAttachment(user.Id) switch
    {
        NotFound => AppResponse.NotFound(),
        HostError error => Busy(error),
        Attachment attachment => Files.Get(attachment.Key) switch
        {
            HostError error => error.IsNotFound ? AppResponse.NotFound() : Busy(error),
            FileDownload file => AppResponse.Bytes(file.Body,"text/plain; charset=utf-8")
                .WithHeader("Content-Disposition","attachment").WithHeader("Cache-Control","private, no-store")
        }
    });

    public static int Quote() => AppRuntime.RunPaymentQuote(meta => new ExportPaymentQuoteOutput
    {
        Reference = GuestJson.GetString(meta,"reference"), Amount = 125, Currency = "usd", Title = "Board tip"
    });

    public static int Confirm() => AppRuntime.RunPaymentConfirm(meta =>
        string.IsNullOrEmpty(GuestJson.GetString(meta,"receipt")) ? AppResponse.BadRequest() : AppResponse.Text("Confirmed"));
}
