using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine.Schema;

internal static class SharedDefinitions
{
    private const int Capacity = 32_768;

    private static readonly BoundedLruCache<WeakReference<CollectionDefinition>> Parsed = new(Capacity);

    private static readonly ConditionalWeakTable<CollectionDefinition, CompiledCollection> Compiled = new();

    public static ParseCollectionSchemaOutcome Parse(string text)
    {
        var key = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan())));
        if (Parsed.TryGet(key, out var held) && held.TryGetTarget(out var shared))
        {
            return shared;
        }

        var parsed = EngineJson.ParseSchema(text);
        if (parsed is CollectionDefinition definition)
        {
            Parsed.Set(key, new WeakReference<CollectionDefinition>(definition));
        }

        return parsed;
    }

    public static CompiledCollection Compile(CollectionDefinition schema, IReadOnlyList<DeleteChildEdge> edges)
    {
        if (Compiled.TryGetValue(schema, out var shared) && SameEdges(shared.DeleteChildren, edges))
        {
            return shared;
        }

        var compiled = new CompiledCollection(schema, edges);
        Compiled.AddOrUpdate(schema, compiled);
        return compiled;
    }

    private static bool SameEdges(IReadOnlyList<DeleteChildEdge> kept, IReadOnlyList<DeleteChildEdge> now)
    {
        if (kept.Count != now.Count)
        {
            return false;
        }

        for (var i = 0; i < kept.Count; i++)
        {
            if (!ReferenceEquals(kept[i], now[i]))
            {
                return false;
            }
        }

        return true;
    }
}
