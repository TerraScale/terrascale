using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

var restore = args[0] == "restore";
var cache = Path.Combine(args[1], "ready-to-run");
Directory.CreateDirectory(cache);
var lines = File.ReadAllLines(args[2]);
var recipe = lines[0];
var references = new Dictionary<string, (string Hash, string[] Dependencies)>(StringComparer.OrdinalIgnoreCase);
var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
foreach (var line in lines.Skip(1))
{
    var fields = line.Split('|');
    var path = fields[0];
    using var stream = File.OpenRead(path);
    using var reader = new PEReader(stream);
    var metadata = reader.GetMetadataReader();
    var name = metadata.GetString(metadata.GetAssemblyDefinition().Name);
    if (fields.Length == 2)
    {
        outputs.Add(name, fields[1]);
        continue;
    }

    var dependencies = metadata.AssemblyReferences
        .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
        .ToArray();
    references.Add(name, (HashFile(path), dependencies));
}

var hits = 0;
foreach (var (name, output) in outputs)
{
    var pending = new Stack<string>();
    var seen = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
    pending.Push(name);
    while (pending.TryPop(out var current))
    {
        if (seen.Add(current) && references.TryGetValue(current, out var reference))
        {
            foreach (var dependency in reference.Dependencies)
            {
                pending.Push(dependency);
            }
        }
    }

    var inputs = new StringBuilder(recipe);
    foreach (var item in seen)
    {
        inputs.Append('|').Append(item).Append('=').Append(references.GetValueOrDefault(item).Hash);
    }

    var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(inputs.ToString())));
    var cached = Path.Combine(cache, Path.GetFileName(output));
    var manifest = cached + ".sha256";
    if (restore)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        if (!references.ContainsKey(name) || !File.Exists(cached) || !File.Exists(manifest)
            || File.ReadAllText(manifest) != key + "|" + HashFile(cached))
        {
            File.Delete(output);
            continue;
        }

        File.Copy(cached, output, true);
        File.SetLastWriteTimeUtc(output, TimeProvider.System.GetUtcNow().UtcDateTime);
        hits++;
    }
    else
    {
        File.Copy(output, cached, true);
        File.WriteAllText(manifest, key + "|" + HashFile(cached));
    }
}

if (restore)
{
    Console.WriteLine($"ReadyToRun cache hit {hits}/{outputs.Count}");
}

static string HashFile(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
}
