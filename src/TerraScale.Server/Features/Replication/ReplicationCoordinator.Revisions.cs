using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private string? _revisionSource;

    private string RevisionSource => _revisionSource ??= Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_config.NodeId)).AsSpan(0, 8));

    public string? RevisionOf(DatabaseInfo database)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (_index.Get(SystemStore.ResolveEngineKey(database.ProjectId, database.Name)) is not { } row)
        {
            return null;
        }

        var oneOrder = database.IsStrong && (!database.IsRegional || database.Regions.Count == 1);
        return oneOrder
            ? string.Create(CultureInfo.InvariantCulture, $"o{row.RestoreEpoch:x}-{row.MaxHlc:x}")
            : string.Create(CultureInfo.InvariantCulture, $"s{row.RestoreEpoch:x}-{row.LastSeq:x}-{RevisionSource}");
    }
}
