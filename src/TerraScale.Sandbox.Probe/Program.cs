using System.Text.Json;
using TerraScale.Sandbox;

var layers = SandboxLayers.All;
var rest = new List<string>();
for (var index = 0; index < args.Length; index++)
{
    if (args[index] == "--without" && index + 1 < args.Length)
    {
        layers &= args[++index] switch
        {
            "landlock" => ~SandboxLayers.Landlock,
            "seccomp" => ~SandboxLayers.Seccomp,
            _ => SandboxLayers.All,
        };
    }
    else
    {
        rest.Add(args[index]);
    }
}

var profile = rest.Count > 0 ? rest[0] : "runtime";
var policy = profile switch
{
    "runtime" => SandboxPolicy.Runtime() with { Layers = layers },
    "compiler" when rest.Count > 1 => SandboxPolicy.Compiler(Path.GetFullPath(rest[1]), SandboxPolicy.ToolRoots([.. rest.Skip(2)])) with { Layers = layers },
    _ => null,
};
if (policy is null)
{
    await Console.Error.WriteLineAsync("usage: TerraScale.Sandbox.Probe [--without landlock|seccomp] runtime | compiler <work folder> [allowed tool path]");
    return 2;
}

using var targets = ProbeTargets.Create();
var state = ProcessSandbox.Apply(policy);
var probes = state.Complete || layers != SandboxLayers.All ? SandboxProbe.Run(policy, targets, rest.Count > 2 ? rest[2] : null) : [];
var passed = state.Complete && probes.All(probe => probe.Passed);
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { layers = layers.ToString(), state, probes, passed }, options));
return passed ? 0 : 1;
