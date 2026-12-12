using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Cli;

internal sealed class CliConnection(Uri endpoint, string projectId, string apiKey)
{
    public Uri Endpoint { get; } = endpoint;
    public string ProjectId { get; } = projectId;
    public string ApiKey { get; } = apiKey;
}

internal readonly union CliConnectionResult(CliConnection, HostingError);

internal static class CliProfile
{
    internal const int MaxKeyLength = 4096;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const string Configure = "Run ts login or set TS_API_URL, TS_PROJECT_ID and TS_API_KEY together.";
    private const string Existing = "A saved profile already exists. Run ts logout before saving a different one.";
    private const string Unavailable = "Could not access the local TerraScale profile. Check your user configuration directory and permissions.";
    private const string Invalid = "The saved profile is invalid or permissions are too broad. Run ts logout and log in again.";

    internal static bool ValidKey(string? key) =>
        key is { Length: > 0 and <= MaxKeyLength } && key.All(static c => c is >= '!' and <= '~');

    internal static bool ValidTarget(string? url, string? projectId, [NotNullWhen(true)] out Uri? endpoint) =>
        Uri.TryCreate(url, UriKind.Absolute, out endpoint)
        && url.Length <= 2048 && !url.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c))
        && (endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback))
        && endpoint.Host.Length > 0 && endpoint.UserInfo.Length == 0 && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0
        && projectId is { Length: >= 1 and <= 128 }
        && projectId.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static async ValueTask<CliConnectionResult> ResolveAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var url = Environment.GetEnvironmentVariable("TS_API_URL");
        var project = Environment.GetEnvironmentVariable("TS_PROJECT_ID");
        var key = Environment.GetEnvironmentVariable("TS_API_KEY");
        if (url is not null || project is not null || key is not null)
        {
            return ValidTarget(url, project, out var endpoint) && ValidKey(key)
                ? new CliConnection(endpoint, project!, key!)
                : HostingError.Invalid("Environment settings are incomplete or invalid. Set TS_API_URL (HTTPS or loopback HTTP), TS_PROJECT_ID and TS_API_KEY together.");
        }

        try
        {
            if (Location() is not { } file || !file.Exists)
            {
                return HostingError.Invalid(Configure);
            }
            if (file.LinkTarget is not null || !PrivateDirectory(file.Directory!))
            {
                return HostingError.Invalid(Invalid);
            }
            await using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!PrivateAccess(stream) || !stream.CanSeek || stream.Length is <= 0 or > 32768)
            {
                return HostingError.Invalid(Invalid);
            }
            var value = await JsonSerializer.DeserializeAsync<CliConnection>(stream, HostingJson.Options, ct);
            return value?.Endpoint is { IsAbsoluteUri: true } saved
                && ValidTarget(saved.OriginalString, value.ProjectId, out _) && ValidKey(value.ApiKey)
                ? value : HostingError.Invalid(Invalid);
        }
        catch (Exception error) when (error is JsonException or FormatException)
        {
            return HostingError.Invalid(Invalid);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return HostingError.Invalid(Unavailable);
        }
    }

    internal static async Task<int> SaveAsync(CliConnection connection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (Location() is not { } file)
            {
                return Program.Error(Unavailable);
            }
            var directory = file.Directory!;
            if (!directory.Exists)
            {
                if (OperatingSystem.IsWindows())
                {
                    directory.Create();
                }
                else
                {
                    Directory.CreateDirectory(directory.FullName, PrivateFile | UnixFileMode.UserExecute);
                }
                directory.Refresh();
            }
            if (!PrivateDirectory(directory))
            {
                return Program.Error(Unavailable);
            }
            if (file.Exists || file.LinkTarget is not null)
            {
                return Program.Error(Existing);
            }
            var temporary = new FileInfo(Path.Combine(directory.FullName, Path.GetRandomFileName()));
            var stream = CreatePrivate(temporary);
            try
            {
                await using (stream)
                {
                    if (!PrivateAccess(stream))
                    {
                        return Program.Error(Unavailable);
                    }
                    await JsonSerializer.SerializeAsync(stream, connection, HostingJson.Options, ct);
                }
                ct.ThrowIfCancellationRequested();
                File.Move(temporary.FullName, file.FullName, overwrite: false);
            }
            finally
            {
                File.Delete(temporary.FullName);
            }
            Console.WriteLine("Saved the project API key in your private CLI profile. Run ts list to check access.");
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Program.Error(Unavailable);
        }
    }

    internal static int Logout()
    {
        try
        {
            if (Location() is not { } file || (file.Directory!.Exists && !PrivateDirectory(file.Directory)))
            {
                return Program.Error(Unavailable);
            }
            if (file.Exists || file.LinkTarget is not null)
            {
                file.Delete();
            }
            Console.WriteLine("Cleared the local profile. Environment variables and server-side API keys remain unchanged.");
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Program.Error(Unavailable);
        }
    }

    private static FileInfo? Location()
    {
        var root = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(root))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
            {
                return null;
            }
            root = Path.Combine(home, ".config");
        }
        return Path.IsPathFullyQualified(root) ? new FileInfo(Path.Combine(root, "terrascale", "profile.json")) : null;
    }

    private static bool PrivateDirectory(DirectoryInfo directory) =>
        directory.LinkTarget is null && (OperatingSystem.IsWindows()
            || (File.GetUnixFileMode(directory.FullName) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0);

    private static FileStream CreatePrivate(FileInfo file)
    {
        if (!OperatingSystem.IsWindows())
        {
            return file.Open(new FileStreamOptions
            {
                Access = FileAccess.Write,
                Mode = FileMode.CreateNew,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                UnixCreateMode = PrivateFile,
            });
        }

        var owner = CurrentUser();
        var acl = new FileSecurity();
        acl.SetOwner(owner);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
        return file.Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.Asynchronous, acl);
    }

    internal static bool PrivateAccess(FileStream stream)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (File.GetUnixFileMode(stream.SafeFileHandle) & ~PrivateFile) == 0;
        }
        return CurrentUserOnly(stream);
    }

    [SupportedOSPlatform("windows")]
    private static bool CurrentUserOnly(FileStream stream)
    {
        var acl = stream.GetAccessControl();
        var owner = CurrentUser();
        return acl.AreAccessRulesProtected && owner.Equals(acl.GetOwner(typeof(SecurityIdentifier)))
            && acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
                .All(rule => rule.AccessControlType == AccessControlType.Deny || rule.IdentityReference.Equals(owner));
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new UnauthorizedAccessException();
    }
}
