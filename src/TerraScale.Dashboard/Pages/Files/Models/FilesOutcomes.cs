namespace TerraScale.Dashboard.Pages.Files.Models;

public sealed record UploadObjectInput(string Bucket, string RequestedKey, string Prefix, string Replace, string Cursor, IFormFile? File);

public sealed record DeleteObjectInput(string Bucket, string Key);

public readonly record struct FilesRedirected(string Url);

public readonly record struct FilesMutated(string Title, string Message, bool ResetUpload = false, string? UploadedKey = null);

public readonly record struct FilesValidationFailed(string Message);

public readonly record struct FilesApiFailed(ApiFailure Failure);

public readonly record struct FilesOverwriteNeeded(string Bucket, string Key);

public readonly union FilesCommandOutcome(FilesRedirected, FilesMutated, FilesValidationFailed, FilesApiFailed, FilesOverwriteNeeded);
