using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public static class SchemaChangeResults
{
    public static IResult Map(AlterCollectionOutcome outcome) => outcome switch
    {
        CollectionDefinition def => Results.Json(def, ServerJson.Options),
        CollectionNotFound nf => RequestAuth.MapEngineError(nf),
        EngineValidationFailure v => RequestAuth.MapEngineError(v),
        UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
        ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
        StorageFailure s => RequestAuth.MapEngineError(s),
    };
}
