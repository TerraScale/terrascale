using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Sdk;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();
builder.WebHost.UseUrls("http://127.0.0.1:5298");
builder.Services.AddRazorComponents();
builder.Services.AddSingleton<Capacity>();
builder.Services.AddSingleton(_ => new TerraScaleClient(new Uri("http://127.0.0.1:5297"), Environment.GetEnvironmentVariable("TRAINER_KEY") ?? throw new InvalidOperationException("Start with run.sh.")));
builder.Services.AddSingleton(services => services.GetRequiredService<TerraScaleClient>().Database("main").Collection<Session>());
var app = builder.Build();
var rules = app.Services.GetRequiredService<Capacity>();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Request-ID"] = context.TraceIdentifier;
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Host.Value != "127.0.0.1:5298" ||
        (HttpMethods.IsPost(context.Request.Method) && context.Request.Headers["Datastar-Request"] != "true"))
    {
        context.Response.StatusCode = 403;
        return;
    }
    await next(context);
});
app.MapStaticAssets();
app.MapGet("/", () => new RazorComponentResult<Host.Board>());
app.MapGet("/stream", StreamAsync);
app.MapPost("/sessions/{id}/{delta:int}", AdjustAsync);
app.MapPost("/reload", () => rules.Deploy() ? Results.NoContent() : Results.UnprocessableEntity());
await app.RunAsync();

static async Task StreamAsync(HttpResponse response, CollectionClient<Session> sessions, Capacity rules, CancellationToken ct)
{
    if (await sessions.SubscribeAsync(cancellationToken: ct) is not CollectionSubscription<Session> changes)
    {
        response.StatusCode = 503;
        return;
    }
    await using (changes)
    {
        response.ContentType = "text/event-stream";
        if (!await SnapshotAsync(response, sessions, rules, ct))
        {
            return;
        }
        await foreach (var change in changes.ReadAllAsync(ct))
        {
            if (!await SnapshotAsync(response, sessions, rules, ct))
            {
                break;
            }
        }
    }
}

static async Task<bool> SnapshotAsync(HttpResponse response, CollectionClient<Session> sessions, Capacity rules, CancellationToken ct)
{
    if (await sessions.ListAsync(cancellationToken: ct) is not TypedQueryPage<Session> page || page.Items.Count != 3)
    {
        await response.WriteAsync("event: datastar-patch-signals\ndata: signals {closed:true}\n\n", ct);
        return false;
    }
    var state = page.Items.ToDictionary(item => item.Id, item => new
    {
        booked = item.Data.Booked,
        capacity = item.Data.Capacity,
        free = rules.Available(item.Data.Capacity, item.Data.Booked)
    });
    var json = System.Text.Json.JsonSerializer.Serialize(new { sessions = state, closed = false });
    await response.WriteAsync($"event: datastar-patch-signals\ndata: signals {json}\n\n", ct);
    await response.Body.FlushAsync(ct);
    return true;
}

static async Task<IResult> AdjustAsync(string id, int delta, CollectionClient<Session> sessions, Capacity rules, CancellationToken ct)
{
    if (delta is not (1 or -1) || id is not ("strength" or "mobility" or "running"))
    {
        return Results.BadRequest();
    }
    if (await sessions.GetAsync(id, ct) is not TypedDocument<Session> current)
    {
        return Message("Não foi possível carregar a turma.");
    }
    var next = current.Data with { Booked = current.Data.Booked + delta };
    if (rules.Available(next.Capacity, next.Booked) < 0)
    {
        return Message("Confira a lotação da turma.");
    }
    var options = new UpdateOptions { ExpectedUpdatedAt = current.UpdatedAt };
    return await sessions.UpdateAsync(id, next, options, ct) switch
    {
        TypedDocument<Session> => Message(""),
        ApiFailure => Message("Não foi possível salvar. Confira a turma e tente de novo.")
    };
}

static IResult Message(string message) => Results.Json(new { message });

[TerraScaleCollection("sessions")]
internal sealed record Session(int Capacity, int Booked);
