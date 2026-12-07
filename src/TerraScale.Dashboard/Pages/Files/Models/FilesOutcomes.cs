namespace TerraScale.Dashboard.Pages.Files.Models;

public sealed record UploadObjectInput(string Bucket, string RequestedKey, IFormFile? File);

public sealed record DeleteObjectInput(string Bucket, string Key);

public readonly record struct FilesRedirected(string Url);

public readonly record struct FilesMutated(string Title, string Message, string? ResetFormId);

public readonly record struct FilesValidationFailed(string Message);

public readonly record struct FilesApiFailed(ApiFailure Failure);

public readonly union FilesCommandOutcome(FilesRedirected, FilesMutated, FilesValidationFailed, FilesApiFailed);
