using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Replication;

public sealed record DatabaseRecordAnswer(bool Found);

public readonly union DatabaseRecordAskOutcome(DatabaseRecordAnswer, PeerRouteMissing, PeerUnreachable, PeerRejected);

public sealed partial class PeerHttpClient
{
    internal ValueTask<DatabaseRecordAskOutcome> FindDatabaseRecordAsync(PeerDescriptor peer, string projectId, string database, CancellationToken cancellationToken) =>
        GetJsonAsync<DatabaseRecordAnswer, DatabaseRecordAskOutcome>(
            peer,
            $"{FindDatabaseRecordEndpoint.Path}?project={Uri.EscapeDataString(projectId)}&database={Uri.EscapeDataString(database)}",
            static found => found,
            static unreachable => unreachable,
            static rejected => rejected,
            cancellationToken,
            static missing => missing);
}
