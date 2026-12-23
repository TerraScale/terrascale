namespace TerraScale.Dashboard.Pages.Functions.Models;

public static class FunctionStarters
{
    public static IReadOnlyList<FunctionSourceEntry> Files { get; } =
    [
        new("index.js",
            """
            export async function hello(ctx, args) {
              ctx.log.info("hello called", { name: args.name ?? null });
              return { message: `Hello, ${args.name ?? "world"}` };
            }

            """),
    ];
}
