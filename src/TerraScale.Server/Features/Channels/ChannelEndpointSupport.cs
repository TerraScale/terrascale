using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Channels;

public static class ChannelEndpointSupport
{
    public static IResult Denied(AccessDenied denied) =>
        RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message);

    public static ChannelScope Scope(AuthorizedDatabase database) =>
        new(database.Project.Id, database.Database.Id);

    public static IResult InvalidChannel() =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_channel", "Channel names are 1 to 96 letters, digits, underscores, colons or hyphens.");
}
