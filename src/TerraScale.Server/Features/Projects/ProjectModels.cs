namespace TerraScale.Server;

public sealed record UpdateProjectRequest(string Name);

public sealed record ItemPage<T>(IReadOnlyList<T> Items, string? NextCursor);
