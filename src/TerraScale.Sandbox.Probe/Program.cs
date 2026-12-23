using System.Text.Json;
using TerraScale.Sandbox;

var profile = args.Length > 0 ? args[0] : "runtime";
var policy = profile switch
{
    "runtime" => SandboxPolicy.Runtime(),
    "compiler" when args.Length > 1 => SandboxPolicy.Compiler(Path.GetFullPath(args[1]), 10, args.Skip(2).Select(Path.GetDirectoryName).OfType<string>().ToArray()),
    _ => null,
};
if (policy is null)
{
    await Console.Error.WriteLineAsync("usage: TerraScale.Sandbox.Probe runtime | compiler <work folder> [allowed tool path]");
    return 2;
}

var state = ProcessSandbox.Apply(policy);
var probes = state.Complete ? SandboxProbe.Run(policy, args.Length > 2 ? args[2] : null) : [];
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { state, probes, passed = state.Complete && probes.All(probe => probe.Passed) }, options));
return state.Complete && probes.All(probe => probe.Passed) ? 0 : 1;
