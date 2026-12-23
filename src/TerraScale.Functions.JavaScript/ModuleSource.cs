using System.Reflection;
using Acornima.Ast;
using Jint;
using Jint.Runtime.Modules;
using JintModule = Jint.Runtime.Modules.Module;

namespace TerraScale.Functions.JavaScript;

internal sealed record LoadedModule(string File, Prepared<Acornima.Ast.Module> Prepared, SourceMap? Map, long SourceBytes);

internal readonly union ModuleParse(LoadedModule, ModuleSyntaxError);

internal sealed record ModuleSyntaxError(string Message, int Line, int Column);

internal static class ModuleSource
{
    public const string MainSpecifier = "terrascale:function";
    public const string ManifestSpecifier = "terrascale:manifest";

    public static Prepared<Script> Web { get; } = Script("web.js");

    public static Prepared<Script> Context { get; } = Script("context.js");

    public static Prepared<Acornima.Ast.Module> Manifest { get; } = Engine.PrepareModule(Text("manifest.js"), ManifestSpecifier);

    public static ModuleParse Parse(string file, string source, SourceMap? map)
    {
        try
        {
            return new LoadedModule(file, Engine.PrepareModule(source, file), map, source.Length);
        }
        catch (ScriptPreparationException failure) when (failure.InnerException is Acornima.ParseErrorException error)
        {
            return new ModuleSyntaxError(error.Description, error.LineNumber, error.Column + 1);
        }
        catch (Acornima.ParseErrorException error)
        {
            return new ModuleSyntaxError(error.Description, error.LineNumber, error.Column + 1);
        }
    }

    private static Prepared<Script> Script(string name) => Engine.PrepareScript(Text(name), "terrascale:" + name, strict: true);

    private static string Text(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"the embedded script {name} is missing");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

internal sealed class FunctionModuleLoader(LoadedModule module) : IModuleLoader
{
    public ResolvedSpecifier Resolve(string? referencingModuleLocation, ModuleRequest moduleRequest)
    {
        var specifier = moduleRequest.Specifier;
        if (referencingModuleLocation is not null || specifier is not (ModuleSource.MainSpecifier or ModuleSource.ManifestSpecifier))
        {
            throw new ModuleImportRefused(specifier);
        }

        return new ResolvedSpecifier(moduleRequest, specifier, null, SpecifierType.Bare);
    }

    public JintModule LoadModule(Engine engine, ResolvedSpecifier resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var prepared = string.Equals(resolved.Key, ModuleSource.ManifestSpecifier, StringComparison.Ordinal) ? ModuleSource.Manifest : module.Prepared;
        return ModuleFactory.BuildSourceTextModule(engine, in prepared);
    }
}

internal sealed class ModuleImportRefused(string specifier)
    : Exception($"import of \"{specifier}\" is not available: bundle every dependency into the function");
