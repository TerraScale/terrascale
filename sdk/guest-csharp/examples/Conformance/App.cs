namespace TerraScale.Guest.Abi;

public static partial class AppExports
{
    private static readonly Router Routes = new Router()
        .Get("/ping", _ => AppResponse.Text("pong"))
        .Get("/hello/:name", request => AppResponse.Text("Hello " + request.Param("name")))
        .Get("/auth", request => request.RequireUser(user => AppResponse.Text(user.Id)))
        .Get("/session", _ => Host.Auth.Session() switch
        {
            SessionInfo session => AppResponse.Text(session.User is null ? "anonymous" : "signed in"),
            HostError => AppResponse.InternalError(),
        })
        .Post("/notes", _ => Notes())
        .Post("/files", _ => Files())
        .Post("/queue", _ => Queue())
        .Post("/room", _ => Host.Realtime.Publish("inbox", "hello") switch
        {
            PublishAck ack => AppResponse.Text(ack.Delivered),
            HostError => AppResponse.InternalError(),
        })
        .Post("/purge", _ => Apps.PurgeCache(["notes"], []) switch
        {
            HostRawOk ok => AppResponse.Text(GuestJson.GetString(ok.Result, "delivered")),
            HostError => AppResponse.InternalError(),
        })
        .Get("/hash", _ => Host.Crypto.Hash("sha256", "abc"u8) switch
        {
            BytePayload hash => AppResponse.Text(Convert.ToHexStringLower(hash.Bytes)),
            HostError => AppResponse.InternalError(),
        });

    public static partial int Handle() => AppRuntime.RunHandle(Routes);

    private static AppResponse Notes() => Host.Db.Insert("notes", w =>
    {
        w.WriteStartObject();
        w.WriteString("title", "hello");
        w.WriteEndObject();
    }) switch
    {
        Document created => Host.Db.Get("notes", created.Id) switch
        {
            Document found => AppResponse.Text(found["title"]),
            NotFound => AppResponse.NotFound(),
            HostError => AppResponse.InternalError(),
        },
        HostError => AppResponse.InternalError(),
    };

    private static AppResponse Files() => Host.Bucket("files").PutText("sample.txt", "abcd") switch
    {
        FileObject file => Host.Bucket("files").Get(file.Key, 1, 2) switch
        {
            FileDownload data => AppResponse.Text(data.Text),
            HostError => AppResponse.InternalError(),
        },
        HostError => AppResponse.InternalError(),
    };

    private static AppResponse Queue() => Host.Queues.Send("inbox", w => w.WriteStringValue("hello")) switch
    {
        QueueSendResponse => Host.Queues.Receive("inbox", 1) switch
        {
            QueueMessageBatch batch => Ack(batch),
            HostError => AppResponse.InternalError(),
        },
        HostError => AppResponse.InternalError(),
    };

    private static AppResponse Ack(QueueMessageBatch batch)
    {
        if (batch.Messages.Count == 0)
        {
            return AppResponse.InternalError();
        }
        var message = batch.Messages[0];
        return Host.Queues.Ack("inbox", message.Id, message.Lease) switch
        {
            QueueAckResponse => AppResponse.Text(message.Payload.GetString() ?? ""),
            HostError => AppResponse.InternalError(),
        };
    }
}
