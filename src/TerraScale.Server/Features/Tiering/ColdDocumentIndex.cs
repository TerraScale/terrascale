using TerraScale.Storage;

namespace TerraScale.Server.Features.Tiering;

public sealed record ColdDocumentIndex(int Levels, SnapshotBlock Root, bool IndependentDeletes);

internal sealed record ColdEntry(string Collection, string FirstId, SnapshotBlock Block);
