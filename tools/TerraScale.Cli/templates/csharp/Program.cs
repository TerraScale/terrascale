using System.Globalization;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
if (builder.Environment.IsDevelopment())
{
    builder.Logging.AddSimpleConsole();
}
else
{
    builder.Logging.AddJsonConsole();
}

if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS"))
    && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"))
    && string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
{
    var port = int.TryParse(
        Environment.GetEnvironmentVariable("PORT")?.Trim(),
        NumberStyles.None,
        CultureInfo.InvariantCulture,
        out var parsed) && parsed is >= 1 and <= 65535
        ? parsed
        : 8080;
    builder.WebHost.UseUrls($"http://*:{port}");
}

var app = builder.Build();
var region = Environment.GetEnvironmentVariable("TS_REGION") ?? "local";

app.Use((context, next) =>
{
    var incoming = context.Request.Headers["X-Request-ID"].FirstOrDefault()?.Trim();
    var requestId = incoming is { Length: > 0 and <= 128 } && incoming.All(static c => c is >= '!' and <= '~')
        ? incoming
        : context.TraceIdentifier;
    context.TraceIdentifier = requestId;
    context.Response.Headers["X-Request-ID"] = requestId;
    return next(context);
});

string[] readMethods = ["GET", "HEAD"];
app.MapMethods("/", readMethods, () => $"Hello from {region}!\n");
app.MapMethods("/health/ready", readMethods, () => "ready\n");
app.MapMethods("/api/region", readMethods, () => new { region });

app.Run();
