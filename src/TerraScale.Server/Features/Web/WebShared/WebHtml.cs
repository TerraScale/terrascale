using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Features.Web.WebShared;

public static class WebHtml
{
    private const double Kilobyte = 1024d;
    private const double Megabyte = Kilobyte * 1024d;
    private const double Gigabyte = Megabyte * 1024d;

    public static string Enc(string? value) => value is null ? string.Empty : WebUtility.HtmlEncode(value);

    public static string Url(string? value) => value is null ? string.Empty : Uri.EscapeDataString(value);

    public static string JsString(string value) => $"\"{JsonEncodedText.Encode(value)}\"";

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024L => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        < 1024L * 1024L => string.Create(CultureInfo.InvariantCulture, $"{bytes / Kilobyte:0.#} KB"),
        < 1024L * 1024L * 1024L => string.Create(CultureInfo.InvariantCulture, $"{bytes / Megabyte:0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / Gigabyte:0.##} GB"),
    };

    public static string FormatDate(DateTimeOffset dt) =>
        dt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    public static string RenderPage(string title, string bodyHtml, string bodyClass = "")
    {
        var classAttr = bodyClass.Length == 0 ? string.Empty : $" class=\"{Enc(bodyClass)}\"";
        return $"""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1" />
            <title>{Enc(title)}</title>
            <link rel="icon" type="image/svg+xml" href="/assets/logo-icon-blue.svg" />
            <link rel="stylesheet" href="/web/app.css" />
            <script type="module" src="/web/datastar.js"></script>
            </head>
            <body{classAttr}>{bodyHtml}</body>
            </html>
            """;
    }

    public static IResult HtmlResult(string html, int statusCode = StatusCodes.Status200OK) =>
        Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, statusCode);
}
