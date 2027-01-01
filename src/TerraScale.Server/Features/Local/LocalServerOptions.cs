using System.Collections;
using System.Globalization;
using System.Security.Cryptography;

namespace TerraScale.Server.Features.Local;

public sealed record LocalServerOptions(int Port, string DataDirectory, bool TemporaryData, string ApiKey, bool AnyAddress) : IDisposable
{
    public const string Command = "local";
    public const string PortVariable = "TS_LOCAL_PORT";
    public const string DataVariable = "TS_LOCAL_DATA";
    public const string KeyVariable = "TS_LOCAL_KEY";
    public const string KeyPrefix = "ts_key_";
    public const string ProjectId = "00000000000000000000000101";
    public const string OwnerId = "00000000000000000000000102";
    public const string ProjectName = "local";
    public const string OwnerEmail = "local@terrascale.invalid";
    public const int DefaultPort = 8080;
    private const int MinKeyLength = 16;
    private const int MaxKeyLength = 200;

    private static readonly string[] OutsidePrefixes = ["TS_", "AWS_", "STRIPE_", "BUCKET_NAME"];
    private static readonly string[] KeptVariables = ["TS_INTERNAL_PORT", "TS_INTERNAL_BIND", "TS_RELEASE", "TS_OPLOG_COMPRESSION"];

    private static readonly (string Category, string Level)[] QuietLogs =
    [
        ("Default", "Warning"),
        ("Microsoft.Hosting.Lifetime", "Warning"),
        ("Microsoft.AspNetCore.Server.Kestrel", "Error"),
        (typeof(Infrastructure.Mail.MailStartupLog).FullName!, "Error"),
    ];

    public const string Usage = $"""
        Usage: TerraScale.Server local [--port PORT] [--data FOLDER] [--key KEY]

        Runs the real server alone, for tests and development. It needs no cluster, no cloud and no sign-up.

          --port PORT    port to listen on (default 8080, or {PortVariable})
          --data FOLDER  keep the data in this folder (or {DataVariable}); without it a temporary folder is used and removed at the end
          --key KEY      API key to accept, ts_key_ and at least 9 letters, digits, _ or - (or {KeyVariable}); without it a new key is printed

        The key has every scope of the project {ProjectId}, which has no plan limits.
        GET /ready answers 200 when the server can be used.
        """;

    public static LocalServerOutcome Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var port = Environment.GetEnvironmentVariable(PortVariable);
        var data = Environment.GetEnvironmentVariable(DataVariable);
        var key = Environment.GetEnvironmentVariable(KeyVariable);
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "--help" or "-h")
            {
                return new LocalServerHelp();
            }

            var separator = args[i].IndexOf('=', StringComparison.Ordinal);
            var name = separator < 0 ? args[i] : args[i][..separator];
            if (name is not ("--port" or "--data" or "--key"))
            {
                return new LocalServerInvalid($"Unknown argument '{name}'.");
            }

            if (separator < 0 && i + 1 >= args.Count)
            {
                return new LocalServerInvalid($"{name} needs a value.");
            }

            var value = separator < 0 ? args[++i] : args[i][(separator + 1)..];
            (port, data, key) = name switch
            {
                "--port" => (value, data, key),
                "--data" => (port, value, key),
                _ => (port, data, value),
            };
        }

        var parsedPort = DefaultPort;
        if (port is { Length: > 0 }
            && (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out parsedPort) || parsedPort is < 1 or > 65535))
        {
            return new LocalServerInvalid($"'{port}' is not a port from 1 to 65535.");
        }

        if (key is { Length: > 0 } && !IsKey(key))
        {
            return new LocalServerInvalid($"The key must start with {KeyPrefix} and have {MinKeyLength} to {MaxKeyLength} letters, digits, _ or -.");
        }

        var temporary = data is not { Length: > 0 };
        return new LocalServerOptions(
            parsedPort,
            temporary ? Directory.CreateTempSubdirectory("terrascale-local-").FullName : Path.GetFullPath(data!),
            temporary,
            key is { Length: > 0 } ? key : KeyPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") is "true" or "1");
    }

    public void ApplyEnvironment()
    {
        foreach (var name in Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(static entry => (string)entry.Key).ToArray())
        {
            if (OutsidePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))
                && !KeptVariables.Contains(name, StringComparer.Ordinal))
            {
                Environment.SetEnvironmentVariable(name, null);
            }
        }

        Environment.SetEnvironmentVariable(ServerConfig.LocalDevVariable, "true");
        Environment.SetEnvironmentVariable("TS_PORT", Port.ToString(CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable("TS_DATA_DIR", DataDirectory);
        Environment.SetEnvironmentVariable("TS_APPS_DOMAIN", "localhost");
        foreach (var (category, level) in QuietLogs)
        {
            var name = $"Logging__LogLevel__{category}";
            if (Environment.GetEnvironmentVariable(name) is not { Length: > 0 })
            {
                Environment.SetEnvironmentVariable(name, level);
            }
        }
    }

    public void Dispose()
    {
        if (TemporaryData && Directory.Exists(DataDirectory))
        {
            Directory.Delete(DataDirectory, recursive: true);
        }
    }

    private static bool IsKey(string key) =>
        key.Length is >= MinKeyLength and <= MaxKeyLength
        && key.StartsWith(KeyPrefix, StringComparison.Ordinal)
        && key.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}

public readonly record struct LocalServerHelp;

public readonly record struct LocalServerInvalid(string Message);

public readonly union LocalServerOutcome(LocalServerOptions, LocalServerHelp, LocalServerInvalid);
