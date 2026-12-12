using TerraScale.Apps;
using static TerraScale.Apps.UI;

public static class App
{
    public static Response Handle(Request request)
    {
        const int limit = 1_000_000;
        var coffee = Math.Clamp(request.Number("coffee"), 0, limit);
        var tea = Math.Clamp(request.Number("tea"), 0, limit - coffee);

        if (request.Method is "GET" or "HEAD" && request.Path == "/api/results")
        {
            return Response.Json($$"""{"coffee":{{coffee}},"tea":{{tea}},"total":{{coffee + tea}}}""");
        }
        if (request.Path != "/")
        {
            return Response.Text("Not found", 404);
        }

        if (request.Method == "POST" && coffee + tea < limit)
        {
            if (request.Action == "coffee")
            {
                request.Set("coffee", ++coffee);
            }
            else if (request.Action == "tea")
            {
                request.Set("tea", ++tea);
            }
        }

        var total = coffee + tea;
        var closed = total == limit;
        var coffeeShare = total == 0 ? 0 : (coffee * 100 + total / 2) / total;
        var teaShare = total == 0 ? 0 : 100 - coffeeShare;

        Node Choice(string title, string action, int votes, int share) =>
            Card(title, Progress(Votes(votes), share), Button($"Vote {action}", action, disabled: closed, tone: "primary"));

        return Page("What should we brew?",
            Grid(Choice("Coffee", "coffee", coffee, coffeeShare), Choice("Tea", "tea", tea, teaShare)),
            Row(Badge(closed ? "Voting closed" : "Live", "primary"),
                Text($"{Votes(total)} in total"), Link("Results (JSON)", "/api/results")))
            .WithBrand("Brew break", "amber")
            .WithDescription("Shared demo poll. Vote as often as you like. Everyone sees the results update live.");
    }

    private static string Votes(int count) => count == 1 ? "1 vote" : $"{count} votes";
}
