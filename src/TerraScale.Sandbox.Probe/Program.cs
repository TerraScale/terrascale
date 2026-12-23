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

if (rest is not ([] or ["runtime"]))
{
    await Console.Error.WriteLineAsync("usage: TerraScale.Sandbox.Probe [--without landlock|seccomp] [runtime]");
    return 2;
}

var policy = SandboxPolicy.Runtime() with { Layers = layers };

using var targets = ProbeTargets.Create();
var state = ProcessSandbox.Apply(policy);
var probes = state.Complete || layers != SandboxLayers.All ? SandboxProbe.Run(policy, targets) : [];
var passed = state.Complete && probes.All(probe => probe.Passed);
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { layers = layers.ToString(), state, probes, passed }, options));
return passed ? 0 : 1;
