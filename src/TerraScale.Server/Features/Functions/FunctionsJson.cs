using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions;

public static class FunctionsJson
{
    public static JsonSerializerOptions Options => ServerJson.Options;

    public static IResult Json<T>(T value, int status = StatusCodes.Status200OK) =>
        Results.Json(value, ServerJson.Options, "application/json", status);
}
