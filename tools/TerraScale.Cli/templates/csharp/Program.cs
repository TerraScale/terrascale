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

var app = builder.Build();
var region = Environment.GetEnvironmentVariable("TS_REGION") ?? "local";

app.Use((context, next) =>
{
    context.Response.Headers["X-Request-ID"] = context.TraceIdentifier;
    return next(context);
});

app.MapGet("/", () => $"Hello from {region}!\n");
app.MapGet("/health/ready", () => "ready\n");
app.MapGet("/api/region", () => new { region });

app.Run();
