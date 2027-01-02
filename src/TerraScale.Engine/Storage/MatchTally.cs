using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal static unsafe class MatchTally
{
    public const string FunctionName = "ts_tally";

    [ThreadStatic]
    private static long _matched;

    public static long Matched => _matched;

    public static void Start() => _matched = 0;

    public static IReadOnlyList<SortKey> Wrap(IReadOnlyList<SortKey> keys) =>
        [keys[0] with { Sql = $"{FunctionName}({keys[0].Sql})" }, .. keys.Skip(1)];

    public static bool Counts(CompiledCollection compiled, IReadOnlyList<SortKey> keys) =>
        Counts(compiled.Schema, keys, compiled.HasCreatedAtIndex);

    public static bool Counts(CollectionDefinition schema, IReadOnlyList<SortKey> keys) =>
        Counts(schema, keys, QueryCompiler.HasDeclaredIndex(schema, "createdAt"));

    public static bool Counts(CollectionDefinition schema, IReadOnlyList<SortKey> keys, bool hasCreatedAtIndex)
    {
        if (!NativeFunctions.AreRegistered || keys.Count == 0 || keys[0].Field == "id")
        {
            return false;
        }

        if (keys[0].Field == "createdAt")
        {
            return !hasCreatedAtIndex;
        }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (string.Equals(schema.Fields[i].Name, keys[0].Field, StringComparison.Ordinal))
            {
                if (schema.Fields[i].Unique || schema.Fields[i].Type == FieldType.Ref)
                {
                    return false;
                }

                break;
            }
        }

        return !QueryCompiler.HasDeclaredIndex(schema, keys[0].Field);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void Run(nint context, int count, nint* arguments)
    {
        _matched++;
        NativeFunctions.ReturnValue(context, arguments[0]);
    }
}
