using System.Buffers;
using System.Text;
using System.Text.Json;
using TerraScale.Apps;
using static TerraScale.Apps.UI;

internal static class App
{
    private const string Lower = "Lower body";
    private const string Upper = "Upper body";
    private const string Core = "Core";

    private sealed class Exercise(string id, string name, string focus, string cue)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string Focus { get; } = focus;
        public string Cue { get; } = cue;
    }

    private static readonly Exercise[] Catalog =
    [
        new("squat", "Bodyweight squat", Lower, "Sit back as if reaching for a chair, then stand tall."),
        new("push-up", "Wall push-up", Upper, "Bend your elbows to bring your chest toward a wall, then press away."),
        new("dead-bug", "Dead bug", Core, "Lie on your back and slowly lower one arm and the opposite leg."),
        new("lunge", "Reverse lunge", Lower, "Step one foot back, bend both knees, then return to standing."),
        new("wall-slide", "Wall slide", Upper, "Rest your back against a wall and slide your arms up and down."),
        new("bird-dog", "Bird dog", Core, "From hands and knees, reach one arm forward and the opposite leg back."),
        new("bridge", "Glute bridge", Lower, "Lie on your back with knees bent and lift your hips off the floor."),
        new("arm-circles", "Arm circles", Upper, "Reach your arms out to the sides and draw small circles in the air."),
        new("plank", "Forearm plank", Core, "Rest on your forearms and toes with your body in a straight line.")
    ];

    public static Response Handle(Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Path == "/api/library" && request.Method == "GET")
        {
            return LibraryJson(request);
        }

        if (request.Path is not ("/" or "/library"))
        {
            return Response.Text("Page not found.", 404);
        }

        if (request.Method == "POST" && request.Action is "add" or "remove")
        {
            var id = request.Field("id");
            if (!Catalog.Any(exercise => exercise.Id == id))
            {
                return Response.Text("Choose an exercise from the catalog.", 400);
            }

            if (request.Action == "add")
            {
                request.Set(id, "saved");
            }
            else
            {
                request.Remove(id);
            }
        }
        else if (request.Method == "POST" && request.Action != "search")
        {
            return Response.Text("Action not found.", 404);
        }

        var library = request.Path == "/library";
        var query = library ? "" : request.Field("q").Trim();
        var focus = library ? "" : request.Field("focus");
        if (query.Length > 100 || focus is not ("" or Lower or Upper or Core))
        {
            return Response.Text("Choose a listed focus and use up to 100 characters for your search.", 400);
        }

        var cards = new List<Node>();
        var savedCount = 0;
        foreach (var exercise in Catalog)
        {
            var saved = request.Get(exercise.Id) == "saved";
            if (saved)
            {
                savedCount++;
            }

            if ((library && !saved) || (focus.Length > 0 && exercise.Focus != focus)
                || !exercise.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            cards.Add(Card(exercise.Name,
                Badge(exercise.Focus, "primary"),
                Text(exercise.Cue),
                Form(saved ? "remove" : "add",
                    Hidden("id", exercise.Id), Hidden("q", query), Hidden("focus", focus),
                    Button(saved ? "Remove from library" : "Add to library", tone: saved ? "default" : "primary"))));
        }

        var navigation = Row(Link($"Catalog ({Catalog.Length})", "/"), Link($"Saved library ({savedCount})", "/library"));
        if (library)
        {
            return Page("Saved exercises", navigation,
                cards.Count == 0
                    ? Card("Your library is empty", Text("Add an exercise from the catalog to keep it here."), Link("Browse exercises", "/"))
                    : Grid([.. cards]));
        }

        return Page("Exercise catalog", navigation,
            Form("search",
                Input("q", "Exercise name", query, "search"),
                Select("focus", "Focus", focus, Option("All areas", ""), Option(Lower, Lower), Option(Upper, Upper), Option(Core, Core)),
                Button("Search", tone: "primary"), Link("Clear filters", "/")),
            Heading($"Showing {cards.Count} of {Catalog.Length} exercises"),
            cards.Count == 0 ? Notice("No matches. Try a shorter name or clear the filters.") : Grid([.. cards]))
            .WithDescription("Find a bodyweight exercise and save it to the shared library.")
            .WithoutLive();
    }

    private static Response LibraryJson(Request request)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteStartArray("exercises");
        var count = 0;
        foreach (var exercise in Catalog)
        {
            if (request.Get(exercise.Id) == "saved")
            {
                writer.WriteStartObject();
                writer.WriteString("id", exercise.Id);
                writer.WriteString("name", exercise.Name);
                writer.WriteString("focus", exercise.Focus);
                writer.WriteEndObject();
                count++;
            }
        }
        writer.WriteEndArray();
        writer.WriteNumber("count", count);
        writer.WriteEndObject();
        writer.Flush();
        return Response.Json(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }
}
