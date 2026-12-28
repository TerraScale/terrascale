using System.Globalization;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public readonly union BodyOutcome<T>(T, FunctionsDenied);

public abstract class FunctionsEndpoint(FunctionsAccess access) : EndpointWithoutRequest<IResult>
{
    public const string Tag = "Functions";

    public const int MaxJsonBytes = 1024 * 1024;

    public const string EnvironmentHeader = "X-TerraScale-Environment";

    public sealed override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        await access.AuthorizeAsync(HttpContext, cancellationToken) switch
        {
            FunctionCaller caller => await RunAsync(caller, cancellationToken),
            FunctionsDenied { Transient: false } denied when await access.CatchUpWithSenderAsync(HttpContext, cancellationToken) => await access.AuthorizeAsync(HttpContext, cancellationToken) switch
            {
                FunctionCaller caller => await RunAsync(caller, cancellationToken),
                FunctionsDenied still => still.Result,
            },
            FunctionsDenied denied => denied.Result,
        };

    protected abstract ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken);

    protected void Document(string summary, string description)
    {
        AuthenticateInHandler();
        Metadata(FunctionsRoute.Instance);
        Tags(Tag);
        Summary(summary);
        Description(description + " Answers 404 not_found while Functions is not enabled for the project's owner.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    protected FunctionsAccess Access => access;

    protected string RouteValue(string name) => DatabaseAccess.RouteValue(HttpContext, name);

    protected string? Query(string name) =>
        HttpContext.Request.Query.TryGetValue(name, out var values) && values.Count > 0 && values[0] is { Length: > 0 } value ? value : null;

    protected string EnvironmentName() =>
        Query("environment") ?? (HttpContext.Request.Headers[EnvironmentHeader].ToString() is { Length: > 0 } header ? header : FunctionNames.Production);

    protected int Limit() =>
        int.TryParse(Query("limit"), NumberStyles.None, CultureInfo.InvariantCulture, out var limit) ? Math.Clamp(limit, 1, 200) : 50;

    protected static IResult Json<T>(T value, int status = StatusCodes.Status200OK) => Results.Json(value, ServerJson.Options, statusCode: status);

    protected static IResult Problem(FunctionProblem problem) => problem.ToResult();

    protected async ValueTask<BodyOutcome<byte[]>> ReadBytesAsync(int maxBytes, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.ContentLength is { } length && length > maxBytes)
        {
            return TooLarge(maxBytes);
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await HttpContext.Request.Body.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > maxBytes)
            {
                return TooLarge(maxBytes);
            }

            buffer.Write(chunk, 0, read);
        }
    }

    protected async ValueTask<BodyOutcome<T>> ReadJsonAsync<T>(CancellationToken cancellationToken)
        where T : class
    {
        var read = await ReadBytesAsync(MaxJsonBytes, cancellationToken);
        if (read is not byte[] bytes)
        {
            return read switch
            {
                FunctionsDenied denied => denied,
                byte[] => new FunctionsDenied(FunctionProblem.Invalid("The request body could not be read.").ToResult()),
            };
        }

        return ParseJson<T>(bytes);
    }

    protected static BodyOutcome<T> ParseJson<T>(byte[] bytes)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0)
        {
            return new FunctionsDenied(FunctionProblem.Invalid("A JSON request body is required.").ToResult());
        }

        try
        {
            return JsonSerializer.Deserialize<T>(bytes, ServerJson.Options) is { } value
                ? value
                : new FunctionsDenied(FunctionProblem.Invalid("A JSON object is required.").ToResult());
        }
        catch (JsonException error)
        {
            return new FunctionsDenied(FunctionProblem.Invalid("The request body is not valid JSON for this route: " + error.Message).ToResult());
        }
    }

    protected static IResult Refused<T>(BodyOutcome<T> body)
        where T : notnull => body switch
        {
            FunctionsDenied denied => denied.Result,
            T => Problem(FunctionProblem.Invalid("The request body could not be read.")),
        };

    protected async ValueTask<FunctionResult<FunctionRecord>> FunctionAsync(FunctionService functions, FunctionCaller caller, bool includeDeleted, CancellationToken cancellationToken) =>
        await functions.FindAsync(caller.ProjectId, RouteValue("function"), includeDeleted, cancellationToken);

    private static FunctionsDenied TooLarge(int maxBytes) =>
        new(RequestAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", $"The request body is larger than {maxBytes} bytes."));
}
