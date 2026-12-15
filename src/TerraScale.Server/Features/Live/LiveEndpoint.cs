using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Live;

public sealed class LivePostEndpoint(LiveGateway gateway) : EndpointWithoutRequest<LiveResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/live");
        Alias("/databases/{database}/live");
        Summary("Stream live query diffs");
        Description("Opens a multiplexed SSE stream for up to 16 reactive queries, documents, searches or aggregates with lossless field diffs, resume digests and optional Datastar scalar signal output (?format=datastar). Set snapshots to true to receive every changed result as a reset frame carrying its full ordered rows, total and digest instead of diffs; unchanged results are not resent, and snapshots cannot be combined with resume or format=datastar. Requires the read scope on API keys; short /databases/{database}/live infers the project from the API key.");
        AuthenticateInHandler();
        Tags("Realtime");
        QueryParameter("format", "Output format: json (default) or datastar for scalar _-prefixed Datastar signal patches.");
        QueryParameter("signal", "Optional _-prefixed signal prefix when format=datastar.");
        Accepts<LiveRequestBody>("application/json");
        ProducesSse();
    }

    public override ValueTask<LiveResult> HandleAsync(CancellationToken cancellationToken) =>
        gateway.PostAsync(HttpContext, cancellationToken);
}

public sealed class LiveGetEndpoint(LiveGateway gateway) : EndpointWithoutRequest<LiveResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/live");
        Alias("/databases/{database}/live");
        Summary("Stream a live query over GET");
        Description("Opens an SSE live query stream configured via query parameters or an encoded q JSON payload. Requires the read scope on API keys; short /databases/{database}/live infers the project from the API key.");
        AuthenticateInHandler();
        Tags("Realtime");
        QueryParameter("collection", "Target collection name when not supplying q.");
        QueryParameter("where", "Optional JSON filter (shorthand or canonical AST).");
        QueryParameter("sort", "Optional comma-separated sort fields, prefix with '-' for descending.");
        QueryParameter("limit", "Optional maximum rows to keep live (1-500).", JsonSchemaType.Integer);
        QueryParameter("id", "Optional single document id to watch.");
        QueryParameter("format", "Output format: json (default) or datastar.");
        QueryParameter("signal", "Optional _-prefixed Datastar signal name when format=datastar.");
        QueryParameter("q", "Optional URL-encoded JSON live request body.");
        ProducesSse();
    }

    public override ValueTask<LiveResult> HandleAsync(CancellationToken cancellationToken) =>
        gateway.GetAsync(HttpContext, null, cancellationToken);
}

public sealed class LiveCollectionGetEndpoint(LiveGateway gateway) : EndpointWithoutRequest<LiveResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/live");
        Alias("/databases/{database}/collections/{collection}/live");
        Summary("Stream live collection query");
        Description("Opens an SSE live query stream scoped to a single collection via query parameters. Requires the read scope on API keys; short /databases/{database}/collections/{collection}/live infers the project from the API key.");
        AuthenticateInHandler();
        Tags("Realtime");
        QueryParameter("where", "Optional JSON filter (shorthand or canonical AST).");
        QueryParameter("sort", "Optional comma-separated sort fields, prefix with '-' for descending.");
        QueryParameter("include", "Optional comma-separated relation names to include.");
        QueryParameter("select", "Optional comma-separated field names to project.");
        QueryParameter("limit", "Optional maximum rows to keep live (1-500).", JsonSchemaType.Integer);
        QueryParameter("id", "Optional single document id to watch.");
        QueryParameter("format", "Output format: json (default) or datastar.");
        QueryParameter("signal", "Optional _-prefixed Datastar signal name when format=datastar.");
        ProducesSse();
    }

    public override ValueTask<LiveResult> HandleAsync(CancellationToken cancellationToken) =>
        gateway.GetAsync(HttpContext, DatabaseAccess.RouteValue(HttpContext, "collection"), cancellationToken);
}
