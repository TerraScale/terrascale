namespace TerraScale.Hosting;

public sealed record AppAttachment(string Folder, string Owner, string Id, bool Play);
public sealed record AppTextFile(string Folder, string Name, string Contents);
public sealed record AppFileScope(AppKey App, string UserId, string Folder);
public sealed record AppFileEntry(string Id, string Name, long Bytes);
public sealed record AppFileList(IReadOnlyList<AppFileEntry> Items);
public sealed record AppFileBody(string Name, byte[] Bytes);
public readonly union AppFileListResult(AppFileList, HostingError);
public readonly union AppFileReadResult(AppFileBody, HostingError);

public sealed record AppFiles(
    Func<AppFileScope, CancellationToken, ValueTask<AppFileListResult>> ListAsync,
    Func<AppFileScope, string, CancellationToken, ValueTask<AppFileReadResult>> ReadAsync,
    Func<AppFileScope, string, string, byte[], CancellationToken, ValueTask<HostingResult>> UploadAsync,
    Func<AppFileScope, string, CancellationToken, ValueTask<HostingResult>> DeleteAsync,
    Func<AppKey, CancellationToken, ValueTask<HostingResult>> PurgeAsync)
{
    public const int MaxBytes = 1024 * 1024;
    public const int MaxFiles = 32;

    public static bool IsId(string value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);

    public static bool IsName(string value) =>
        value is { Length: >= 1 and <= 100 } && !value.StartsWith('.') && value.Trim() == value
        && value.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ' ' or '(' or ')');

    internal const string UploadPrefix = "_uploads-";

    internal static string? MediaType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".mp3" => "audio/mpeg",
        ".ogg" => "audio/ogg",
        ".wav" => "audio/wav",
        _ => null,
    };

    public static bool IsValid(AppFileScope scope) =>
        scope is not null && AppOrigins.IsValidName(scope.App.Name)
        && IsId(scope.UserId) && (AppValidation.IsField(scope.Folder)
            || scope.Folder is not null && scope.Folder.StartsWith(UploadPrefix, StringComparison.Ordinal)
                && AppValidation.IsField(scope.Folder[UploadPrefix.Length..]));
}
