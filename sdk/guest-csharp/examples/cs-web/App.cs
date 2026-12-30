using System.Net;
using System.Text;

namespace TerraScale.Guest.Abi;

public static partial class AppExports
{
    private static readonly Router Routes = new Router().Get("/", List).Post("/", Add);

    public static partial int Handle() => AppRuntime.RunHandle(Routes);

    private static AppResponse Add(AppRequest request)
    {
        if (request.Tenant is null || request.User is null)
        {
            return AppResponse.Unauthorized();
        }

        var title = request.FormField("title").Trim();
        if (title.Length is < 1 or > 120)
        {
            return AppResponse.BadRequest("Enter a title of up to 120 characters.");
        }

        return Host.Db.Insert("items", writer =>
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
        if (request.Tenant is null || request.User is null)
        {
            return AppResponse.Unauthorized();
        }

        return Host.Db.Query("items", new DbQuery().Limit(50)) switch
        {
            DocumentPage page => Render(page, request.Tenant),
            HostError => AppResponse.InternalError(),
        };
    }

    private static AppResponse Render(DocumentPage page, RequestTenant tenant)
    {
        var rows = new StringBuilder();
        foreach (var item in page.Items)
        {
            rows.Append("<li>").Append(WebUtility.HtmlEncode(item["title"])).Append("</li>");
        }

        return AppResponse.Html($$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Team list</title><script type="module" src="/assets/datastar.js"></script></head>
            <body><main id="list"><h1>{{WebUtility.HtmlEncode(tenant.Slug ?? tenant.ExternalId)}}</h1>
            <form method="post" data-on:submit__prevent="@post('/', {contentType: 'form'})">
            <label>New item <input name="title" required maxlength="120"></label>
            <button>Add</button></form><ul>{{rows}}</ul></main></body></html>
            """).WithHeader("Cache-Control", "private, no-store");
    }
}
