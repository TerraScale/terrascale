using TerraScale.Engine;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public static class BulkResults
{
    public static IResult Map(BulkWriteOutcome outcome) => outcome switch
    {
        BulkWriteResponse response => DirectJson.BulkWrite(response),
        BulkWriteLimitExceeded => BatchReservation.Exceeded(),
        CollectionNotFound nf => RequestAuth.MapEngineError(nf),
        EngineValidationFailure v => RequestAuth.MapEngineError(v),
        UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
        ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
        StorageFailure s => RequestAuth.MapEngineError(s),
    };
}
