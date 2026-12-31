using System.Net;
using System.Text;

namespace TerraScale.Guest.Abi;

public static partial class AppExports
{
    private static readonly Router Routes = new Router().Get("/", List).Post("/", Add);

    public static partial int Handle() => AppRuntime.RunHandle(Routes);

    private static AppResponse Add(AppRequest request)
    {
        var title = request.FormField("title");
        if (title.Length == 0)
        {
            return AppResponse.BadRequest("Title required");
        }

        return Host.Db.Insert("notes", writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("title", title);
            writer.WriteEndObject();
        }) switch
        {
            Document => List(request),
            HostError => AppResponse.InternalError(),
        };
    }

    private static AppResponse List(AppRequest request)
    {
        return Host.Db.Query("notes", new DbQuery().Limit(50)) switch
        {
            DocumentPage page => Render(page, request),
            HostError => AppResponse.InternalError(),
        };
    }

    private static AppResponse Render(DocumentPage page, AppRequest request)
    {
        var rows = new StringBuilder();
        foreach (var item in page.Items)
        {
            rows.Append("<li>").Append(WebUtility.HtmlEncode(item["title"])).Append("</li>");
        }

        return AppResponse.Html($$"""
            <!doctype html><meta charset="utf-8"><title>Notes</title>{{request.AutoUpdateScript()}}
            <h1>Notes</h1><form method="post"><label>Title <input name="title" required maxlength="120"></label>
            <button>Add note</button></form><ul>{{rows}}</ul>
            """);
    }
}
