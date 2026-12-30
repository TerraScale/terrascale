using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using TerraScale.Guest;

namespace TerraScale.Guest.Abi;

public sealed record NotePayload(string Title, string Body, string? AttachmentKey);
public sealed record NoteQueueMessage(string NoteId, string Action);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NotePayload))]
[JsonSerializable(typeof(NoteQueueMessage))]
internal sealed partial class NotesJsonContext : JsonSerializerContext;

public static partial class AppExports
{
    private const string NotesCollection = "notes";
    private const string AttachmentsBucket = "attachments";
    private const string NotesRoom = "notes";
    private const string EventsQueue = "note_events";

    private static readonly Router AppRouter = BuildRouter();

    public static partial int Handle() => AppRuntime.RunHandle(AppRouter);
    public static partial int RenderNotes() => AppRuntime.RunLiveRender(RenderLiveUpdate);
    public static partial int OnCron() => AppRuntime.RunCron(RunPruneCron);
    public static partial int OnQueueMessage() => AppRuntime.RunQueue(ProcessNoteEvent);

    private static Router BuildRouter() =>
        new Router()
            .Get("/", HomePage)
            .Get("/live", LiveStream)
            .Get("/notes", ListNotes)
            .Post("/notes", CreateNote)
            .Get("/notes/:id", GetNote)
            .Delete("/notes/:id", DeleteNote)
            .Put("/files/*key", PutFile)
            .Get("/files/*key", GetFile);

    private static AppResponse HomePage(AppRequest request)
    {
        var listHtml = RenderNotesListHtml(out var count);
        var page =
            "<!doctype html><html><head><meta charset=\"utf-8\"><title>Notes</title></head><body>" +
            $"<h1>Notes ({count})</h1>" +
            "<form method=\"post\" action=\"/notes\">" +
            "<input name=\"title\" placeholder=\"Title\" required>" +
            "<textarea name=\"body\" placeholder=\"Body\"></textarea>" +
            "<button type=\"submit\">Save</button></form>" +
            listHtml +
            "</body></html>";
        return AppResponse.Html(page);
    }

    private static AppResponse LiveStream(AppRequest request)
    {
        var html = RenderNotesListHtml(out var count);
        return new LiveBuilder("render_notes")
            .Watch(NotesCollection)
            .Room(NotesRoom)
            .Html(html, "#notes-list")
            .Signals(w =>
            {
                w.WriteStartObject();
                w.WriteNumber("count", count);
                w.WriteEndObject();
            })
            .Build();
    }

    private static LiveRenderResponse RenderLiveUpdate(LiveRenderRequest request)
    {
        var html = RenderNotesListHtml(out var count);
        return new LiveRenderResponse()
            .Elements(html, "#notes-list")
            .Signals(w =>
            {
                w.WriteStartObject();
                w.WriteNumber("count", count);
                w.WriteEndObject();
            });
    }

    private static AppResponse ListNotes(AppRequest request)
    {
        var query = new DbQuery().OrderBy("createdAt", descending: true).Limit(50);
        return Host.Db.Query(NotesCollection, query) switch
        {
            DocumentPage page => AppResponse.Json(w =>
            {
                w.WriteStartObject();
                w.WriteStartArray("items");
                for (var i = 0; i < page.Items.Count; i++)
                {
                    var doc = page.Items[i];
                    w.WriteStartObject();
                    w.WriteString("id", doc.Id);
                    w.WriteString("title", doc["title"]);
                    w.WriteString("body", doc["body"]);
                    w.WriteString("attachmentKey", doc["attachmentKey"]);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }),
            HostError err => AppResponse.InternalError(err.Message),
        };
    }

    private static AppResponse CreateNote(AppRequest request)
    {
        var title = "";
        var body = "";
        string? attachmentText = null;

        var contentType = request.Header("content-type") ?? "";
        if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            switch (request.ReadJson(NotesJsonContext.Default.NotePayload))
            {
                case NotePayload payload:
                    title = payload.Title.Trim();
                    body = payload.Body;
                    break;
                case HostError err:
                    return AppResponse.BadRequest(err.Message);
            }
        }
        else
        {
            title = request.FormField("title").Trim();
            body = request.FormField("body");
            attachmentText = request.FormField("attachment");
        }

        if (title.Length == 0)
        {
            return AppResponse.BadRequest("Title is required.");
        }

        string? attachmentKey = null;
        if (!string.IsNullOrEmpty(attachmentText))
        {
            var key = $"notes/{request.Id}.txt";
            switch (Host.Bucket(AttachmentsBucket).PutText(key, attachmentText))
            {
                case FileObject saved:
                    attachmentKey = saved.Key;
                    break;
                case HostError err:
                    return AppResponse.InternalError(err.Message);
            }
        }

        var created = Host.Db.Insert(NotesCollection, new NotePayload(title, body, attachmentKey), NotesJsonContext.Default.NotePayload);
        return created switch
        {
            Document doc => FinalizeCreatedNote(doc),
            HostError err => AppResponse.InternalError(err.Message),
        };
    }

    private static AppResponse FinalizeCreatedNote(Document doc)
    {
        _ = Host.Queues.Send(EventsQueue, new NoteQueueMessage(doc.Id, "created"), NotesJsonContext.Default.NoteQueueMessage);
        _ = Host.Realtime.Publish(NotesRoom, "note_created", w =>
        {
            w.WriteStartObject();
            w.WriteString("id", doc.Id);
            w.WriteEndObject();
        });
        _ = Host.Log.Info("note created", w =>
        {
            w.WriteStartObject();
            w.WriteString("noteId", doc.Id);
            w.WriteEndObject();
        });

        return AppResponse.Json(w =>
        {
            w.WriteStartObject();
            w.WriteString("id", doc.Id);
            w.WriteString("title", doc["title"]);
            w.WriteString("attachmentKey", doc["attachmentKey"]);
            w.WriteEndObject();
        }, 201);
    }

    private static AppResponse GetNote(AppRequest request)
    {
        var id = request.Param("id");
        return Host.Db.Get(NotesCollection, id) switch
        {
            Document doc => AppResponse.Json(w =>
            {
                w.WriteStartObject();
                w.WriteString("id", doc.Id);
                w.WriteString("title", doc["title"]);
                w.WriteString("body", doc["body"]);
                w.WriteString("attachmentKey", doc["attachmentKey"]);
                w.WriteEndObject();
            }),
            NotFound => AppResponse.NotFound("Note not found."),
            HostError err => AppResponse.InternalError(err.Message),
        };
    }

    private static AppResponse DeleteNote(AppRequest request)
    {
        var id = request.Param("id");
        return Host.Db.Delete(NotesCollection, id) switch
        {
            DeletedFlag => AppResponse.NoContent(),
            HostError err => err.IsNotFound ? AppResponse.NotFound("Note not found.") : AppResponse.InternalError(err.Message),
        };
    }

    private static AppResponse PutFile(AppRequest request)
    {
        var key = request.Param("key");
        if (key.Length == 0)
        {
            return AppResponse.BadRequest("File key is required.");
        }

        var contentType = request.Header("content-type") ?? "application/octet-stream";
        return Host.Bucket(AttachmentsBucket).Put(key, request.Body.Span, contentType) switch
        {
            FileObject saved => AppResponse.Json(w =>
            {
                w.WriteStartObject();
                w.WriteString("key", saved.Key);
                w.WriteNumber("sizeBytes", saved.SizeBytes);
                w.WriteString("contentType", saved.ContentType);
                w.WriteEndObject();
            }, 201),
            HostError err => AppResponse.InternalError(err.Message),
        };
    }

    private static AppResponse GetFile(AppRequest request)
    {
        var key = request.Param("key");
        return Host.Bucket(AttachmentsBucket).Get(key) switch
        {
            FileDownload file => AppResponse.Bytes(file.Body, file.Object.ContentType),
            HostError err => err.IsNotFound ? AppResponse.NotFound("File not found.") : AppResponse.InternalError(err.Message),
        };
    }

    private static BackgroundOutcome RunPruneCron(CronEvent ev)
    {
        _ = Host.Log.Info("prune cron executed", w =>
        {
            w.WriteStartObject();
            w.WriteString("name", ev.Name);
            w.WriteString("scheduledAt", ev.ScheduledAt);
            w.WriteEndObject();
        });
        return BackgroundOk.Value;
    }

    private static BackgroundOutcome ProcessNoteEvent(QueueMessageEvent ev)
    {
        return ev.DecodePayload(NotesJsonContext.Default.NoteQueueMessage) switch
        {
            NoteQueueMessage msg => SaveAuditFile(ev.Id, msg),
            HostError err => new BackgroundFailure(err.Message),
        };
    }

    private static BackgroundOutcome SaveAuditFile(string messageId, NoteQueueMessage msg)
    {
        var key = $"audit/{messageId}.txt";
        var content = $"{msg.Action}:{msg.NoteId}";
        return Host.Bucket(AttachmentsBucket).PutText(key, content) switch
        {
            FileObject => BackgroundOk.Value,
            HostError err => new BackgroundFailure(err.Message),
        };
    }

    private static string RenderNotesListHtml(out int count)
    {
        var sb = new StringBuilder();
        sb.Append("<ul id=\"notes-list\">");
        count = 0;
        switch (Host.Db.Query(NotesCollection, new DbQuery().Limit(50)))
        {
            case DocumentPage page:
                count = page.Items.Count;
                for (var i = 0; i < page.Items.Count; i++)
                {
                    var doc = page.Items[i];
                    sb.Append("<li><strong>");
                    sb.Append(WebUtility.HtmlEncode(doc["title"]));
                    sb.Append("</strong> ");
                    sb.Append(WebUtility.HtmlEncode(doc["body"]));
                    sb.Append("</li>");
                }

                break;
            case HostError:
                sb.Append("<li>Failed to load notes.</li>");
                break;
        }

        sb.Append("</ul>");
        return sb.ToString();
    }
}
