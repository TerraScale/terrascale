using System.Text.Json;

namespace TerraScale.Cli.Auth;

internal static partial class CliConnections
{
    internal sealed record DoctorSession(Uri? Server, string? Project, string? Token, DateTimeOffset? ExpiresAt)
    {
        public override string ToString() => "TerraScale session";
    }

    internal static async Task<DoctorSession> InspectAsync(string directory, CancellationToken ct)
    {
        var url = Program.ReadEnv("TS_API_URL", "TS_URL", "TERRASCALE_URL");
        var project = Program.ReadEnv("TS_PROJECT_ID", "TERRASCALE_PROJECT_ID");
        var key = Program.ReadEnv("TS_API_KEY", "TS_KEY", "TERRASCALE_API_KEY");
        if (url is not null || project is not null || key is not null)
        {
            return new DoctorSession(Endpoint(url), ValidProjectId(project) ? project : null,
                string.IsNullOrWhiteSpace(key) || Program.HasControlChars(key) ? null : key, null);
        }
        try
        {
            var link = await ReadLinkAsync(LinkPath(directory), ct);
            if (link is null || Endpoint(link.Endpoint) is not { } server)
            {
                return new DoctorSession(null, null, null, null);
            }
            var store = new SessionStore(server);
            if (!store.Trusted)
            {
                return new DoctorSession(null, null, null, null);
            }
            var session = await store.ReadAsync(ct);
            return new DoctorSession(server, ValidProjectId(link.ProjectId) ? link.ProjectId : null,
                session?.Endpoint == server.AbsoluteUri && !string.IsNullOrWhiteSpace(session.AccessToken) &&
                !Program.HasControlChars(session.AccessToken) ? session.AccessToken : null, session?.ExpiresAt);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new DoctorSession(null, null, null, null);
        }
    }
}
