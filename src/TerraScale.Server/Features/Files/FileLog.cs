namespace TerraScale.Server.Features.Files;

internal static partial class FileLog
{
    [LoggerMessage(EventId = 4101, Level = LogLevel.Error, Message = "Recording metadata for object {Bucket}/{Key} failed: {Reason}")]
    internal static partial void MetadataCommitFailed(ILogger logger, string bucket, string key, string reason);

    [LoggerMessage(EventId = 4102, Level = LogLevel.Critical, Message = "Restoring the previous blob for object {Bucket}/{Key} failed: {Reason}")]
    internal static partial void RestoreFailed(ILogger logger, string bucket, string key, string reason);

    [LoggerMessage(EventId = 4103, Level = LogLevel.Error, Message = "Storing the blob for object {Bucket}/{Key} failed: {Reason}")]
    internal static partial void BlobWriteFailed(ILogger logger, string bucket, string key, string reason);
}
