namespace TerraScale.Ui.Runtime;

public static partial class CodeSyntaxTokenizer
{
    private enum SyntaxLanguage
    {
        Plain,
        CSharp,
        TypeScript,
        Go,
        Rust,
        Json,
        Shell,
        Http,
        Markup,
    }

    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "and", "as", "async", "await", "base", "bool", "break", "byte", "case", "catch",
        "char", "checked", "class", "const", "continue", "decimal", "default", "delegate", "do",
        "double", "dynamic", "else", "enum", "event", "explicit", "extern", "false", "file", "finally",
        "fixed", "float", "for", "foreach", "from", "get", "global", "goto", "if", "implicit", "in",
        "init", "int", "interface", "internal", "is", "lock", "long", "namespace", "new", "nint",
        "not", "nuint", "null", "object", "operator", "or", "out", "override", "params", "partial",
        "private", "protected", "public", "readonly", "record", "ref", "required", "return", "sbyte",
        "scoped", "sealed", "select", "set", "short", "sizeof", "stackalloc", "static", "string",
        "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked",
        "union", "unsafe", "ushort", "using", "value", "var", "virtual", "void", "volatile", "when",
        "where", "while", "with", "yield",
    };

    private static readonly HashSet<string> TypeScriptKeywords = new(StringComparer.Ordinal)
    {
        "any", "as", "async", "await", "bigint", "boolean", "break", "case", "catch", "class",
        "const", "continue", "debugger", "declare", "default", "delete", "do", "else", "enum",
        "export", "extends", "false", "finally", "for", "from", "function", "get", "if", "implements",
        "import", "in", "infer", "instanceof", "interface", "is", "keyof", "let", "module", "namespace",
        "never", "new", "null", "number", "object", "of", "override", "package", "private", "protected",
        "public", "readonly", "return", "satisfies", "set", "static", "string", "super", "switch",
        "symbol", "this", "throw", "true", "try", "type", "typeof", "undefined", "unique", "unknown",
        "var", "void", "while", "with", "yield",
    };

    private static readonly HashSet<string> GoKeywords = new(StringComparer.Ordinal)
    {
        "any", "append", "bool", "break", "byte", "cap", "case", "chan", "clear", "close",
        "comparable", "complex", "complex64", "complex128", "const", "continue", "copy", "default",
        "defer", "delete", "else", "error", "fallthrough", "false", "float32", "float64", "for",
        "func", "go", "goto", "if", "imag", "import", "int", "int8", "int16", "int32", "int64",
        "interface", "iota", "len", "make", "map", "max", "min", "new", "nil", "package", "panic",
        "range", "real", "recover", "return", "rune", "select", "string", "struct", "switch", "true",
        "type", "uint", "uint8", "uint16", "uint32", "uint64", "uintptr", "var",
    };

    private static readonly HashSet<string> RustKeywords = new(StringComparer.Ordinal)
    {
        "as", "async", "await", "bool", "break", "char", "const", "continue", "crate", "dyn", "else",
        "enum", "extern", "f32", "f64", "false", "fn", "for", "i8", "i16", "i32", "i64", "i128", "if",
        "impl", "in", "isize", "let", "loop", "match", "mod", "move", "mut", "pub", "ref", "return",
        "self", "Self", "static", "str", "struct", "super", "trait", "true", "type", "u8", "u16",
        "u32", "u64", "u128", "unsafe", "use", "usize", "where", "while",
    };

    private static readonly HashSet<string> HttpMethods = new(StringComparer.Ordinal)
    {
        "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS",
    };

    private static SyntaxLanguage ResolveLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return SyntaxLanguage.Plain;
        }

        return language.Trim().ToLowerInvariant() switch
        {
            "c#" or "csharp" or "cs" or ".net" or "dotnet" => SyntaxLanguage.CSharp,
            "typescript" or "ts" or "tsx" or "javascript" or "js" or "jsx" => SyntaxLanguage.TypeScript,
            "go" or "golang" => SyntaxLanguage.Go,
            "rust" or "rs" => SyntaxLanguage.Rust,
            "json" or "jsonc" => SyntaxLanguage.Json,
            "shell" or "bash" or "sh" or "zsh" or "curl" or "cli" => SyntaxLanguage.Shell,
            "http" => SyntaxLanguage.Http,
            "html" or "xml" or "svg" or "razor" or "csproj" => SyntaxLanguage.Markup,
            _ => SyntaxLanguage.Plain,
        };
    }

    private static HashSet<string> KeywordsFor(SyntaxLanguage language) => language switch
    {
        SyntaxLanguage.CSharp => CSharpKeywords,
        SyntaxLanguage.TypeScript => TypeScriptKeywords,
        SyntaxLanguage.Go => GoKeywords,
        SyntaxLanguage.Rust => RustKeywords,
        _ => CSharpKeywords,
    };
}
