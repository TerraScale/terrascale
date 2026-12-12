using System.Globalization;
using TerraScale.Hosting;
using Table = System.Collections.Generic.IDictionary<string, object>;

namespace TerraScale.Cli;

internal static partial class StackManifest
{
    private sealed class Reader(bool compose)
    {
        private HostingError? _error;
        private readonly HashSet<string> _volumes = new(StringComparer.Ordinal);

        public StackManifestResult Read(Table root, string defaultName)
        {
            var options = root;
            if (compose)
            {
                CheckKeys(root, "Compose", "name", "services", "volumes", "x-terrascale");
                options = Mapping(root, "x-terrascale");
                CheckKeys(options, "x-terrascale", "regions", "replicas", "ready_path");
                foreach (var (key, value) in Mapping(root, "volumes"))
                {
                    if (!StackRules.ValidVolume(key) || (value != YamlNull && value is not Table { Count: 0 }))
                    {
                        return Invalid("Declare plain named volumes under volumes. Host paths and custom volume drivers are unsupported.");
                    }
                    _volumes.Add(key);
                }
            }
            else
            {
                CheckKeys(root, "TOML", "name", "regions", "services", "replicas");
            }

            var name = Text(root, "name") ?? defaultName;
            var regions = Strings(options, "regions") ?? (compose ? ["gru"] : []);
            var replicas = Number(options, "replicas", 1);
            var ready = compose ? Text(options, "ready_path") : null;
            var services = Mapping(root, "services");
            if (_error is not null)
            {
                return _error;
            }
            if (string.IsNullOrWhiteSpace(name) || regions.Length == 0 || services.Count == 0)
            {
                return Invalid("A stack requires a name, at least one region and a services mapping.");
            }

            List<StackService> result = [];
            foreach (var (serviceName, definition) in services)
            {
                if (definition is not Table service)
                {
                    return Invalid("Each service must be a mapping with an image.");
                }

                var spec = ReadService(serviceName, service, ready);
                if (_error is not null)
                {
                    return _error;
                }
                result.Add(spec);
            }

            if (result.Count(service => service.Port is not null) != 1)
            {
                return Invalid(compose
                    ? "Publish exactly one HTTP port in the stack. Use expose for private services."
                    : "Set port on exactly one service. Other services remain private.");
            }
            return new StackSpec(name, regions, result, replicas);
        }

        private StackService ReadService(string name, Table service, string? ready)
        {
            int? port = null;
            if (compose)
            {
                CheckKeys(service, "Compose service", "image", "user", "command", "depends_on", "environment", "x-secrets", "volumes",
                    "ports", "expose", "x-cpu-milli", "x-memory-mib");
                if (Strings(service, "ports") is { } ports)
                {
                    if (ports.Length != 1 || !TryPort(ports[0], true, out var parsed))
                    {
                        Fail("Use one TCP port in ports, such as [8080] or [\"80:8080\"]. Host IPs and ranges are unsupported.");
                    }
                    else
                    {
                        port = parsed;
                    }
                }

                if (Strings(service, "expose")?.Any(value => !TryPort(value, false, out _)) == true)
                {
                    Fail("Use a list of private TCP port numbers for expose.");
                }
            }
            else
            {
                CheckKeys(service, "TOML service", "image", "user", "command", "depends_on", "environment", "secrets", "volumes",
                    "port", "ready_path", "cpu_milli", "memory_mib");
                if (service.ContainsKey("port"))
                {
                    port = Number(service, "port", 0);
                }

                ready = Text(service, "ready_path");
                if (ready is not null && port is null)
                {
                    Fail("Set ready_path on the service with the public HTTP port.");
                }
            }

            var image = Text(service, "image");
            if (string.IsNullOrWhiteSpace(image))
            {
                Fail("Each service needs a nonempty image.");
            }

            var volumes = Strings(service, "volumes");
            if (volumes?.Any(volume => !ValidVolume(volume)) == true)
            {
                Fail(compose
                    ? "Mount named volumes declared under volumes using name:/absolute/path. Host paths are unsupported."
                    : "Mount named volumes using name:/absolute/path. Host paths are unsupported.");
            }

            return new StackService(name, image ?? "", port, port is null ? null : ready ?? "/",
                Strings(service, "command"), EnvironmentValues(service, "environment"),
                EnvironmentValues(service, compose ? "x-secrets" : "secrets"), Strings(service, "depends_on"),
                volumes, Number(service, compose ? "x-cpu-milli" : "cpu_milli", 250),
                Number(service, compose ? "x-memory-mib" : "memory_mib", 256), Text(service, "user"));
        }

        private static bool TryPort(string value, bool published, out int port)
        {
            port = 0;
            if (value.EndsWith("/tcp", StringComparison.Ordinal))
            {
                value = value[..^4];
            }

            if (published && value.IndexOf(':') is var split and >= 0)
            {
                if (!int.TryParse(value.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out var host)
                    || host is < 1 or > 65535)
                {
                    return false;
                }
                value = value[(split + 1)..];
            }

            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;
        }

        private bool ValidVolume(string value)
        {
            var split = value.IndexOf(':');
            return split > 0 && StackRules.ValidVolume(value[..split]) && (!compose || _volumes.Contains(value[..split]))
                && value[(split + 1)..] is { Length: > 1 } target && target[0] == '/'
                && !target.Contains(':') && !target.Contains('\\') && !target.Split('/').Skip(1).Any(part => part is "" or "." or "..");
        }

        private Dictionary<string, string>? EnvironmentValues(Table service, string key)
        {
            if (!service.TryGetValue(key, out var input))
            {
                return null;
            }
            Dictionary<string, string> values = new(StringComparer.Ordinal);
            if (key == "environment" && input is IList<object> entries)
            {
                foreach (var entry in entries)
                {
                    if (entry is not string text || text.IndexOf('=') is not (var split and > 0) || !Literal(text)
                        || !values.TryAdd(text[..split], text[(split + 1)..]))
                    {
                        Fail("Use a list of unique KEY=value entries. Reading host environment variables is unsupported.");
                        break;
                    }
                }
                return values;
            }

            foreach (var (name, raw) in Mapping(service, key))
            {
                if (raw is not string text || !Literal(text))
                {
                    Fail($"Use a string for every {key} value. Reading host environment variables is unsupported.");
                    break;
                }
                values.Add(name, text);
            }
            return values;
        }

        private void CheckKeys(Table table, string scope, params ReadOnlySpan<string> allowed)
        {
            foreach (var key in table.Keys)
            {
                if (!allowed.Contains(key))
                {
                    var label = key.Length is > 0 and <= 48 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                        ? $" '{key}'" : "";
                    Fail($"Unsupported {scope} field{label}.");
                    return;
                }
            }
        }

        private Table Mapping(Table table, string key)
        {
            if (table.TryGetValue(key, out var raw))
            {
                if (raw is Table fields)
                {
                    return fields;
                }
                Fail($"Expected a mapping for {key}.");
            }
            return new Dictionary<string, object>(StringComparer.Ordinal);
        }

        private string? Text(Table table, string key)
        {
            if (!table.TryGetValue(key, out var value))
            {
                return null;
            }
            if (value is string text && Literal(text))
            {
                return text;
            }
            Fail($"Expected a string for {key}.");
            return null;
        }

        private string[]? Strings(Table table, string key)
        {
            if (!table.TryGetValue(key, out var value))
            {
                return null;
            }
            if (value is not IList<object> list || !list.All(item => item is string text && Literal(text)))
            {
                Fail($"Use a list of strings for {key}.");
                return null;
            }
            return [.. list.Cast<string>()];
        }

        private int Number(Table table, string key, int defaultValue)
        {
            if (!table.TryGetValue(key, out var value))
            {
                return defaultValue;
            }
            if (value is long number and > 0 and <= int.MaxValue)
            {
                return (int)number;
            }
            if (compose && value is string text && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                && parsed > 0)
            {
                return parsed;
            }
            Fail($"Use a positive integer for {key}.");
            return defaultValue;
        }

        private bool Literal(string value)
        {
            if (value.Contains('$'))
            {
                Fail("Host variable expansion is unsupported. Use secrets in TOML or x-secrets in Compose for secret references.");
                return false;
            }
            return true;
        }

        private void Fail(string message) => _error ??= Invalid(message);
    }
}
