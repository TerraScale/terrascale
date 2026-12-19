using System.Collections.Concurrent;

namespace TerraScale.Ui.Runtime;

public static partial class CodeSyntaxTokenizer
{
    private const int MaxCacheEntries = 512;
    private const int MaxCachedCodeLength = 32768;

    private static readonly ConcurrentDictionary<(SyntaxLanguage Language, string Code), IReadOnlyList<CodeSyntaxToken>> Cache = new();

    public static IReadOnlyList<CodeSyntaxToken> Tokenize(string? code, string? language)
    {
        if (string.IsNullOrEmpty(code))
        {
            return [];
        }

        var resolved = ResolveLanguage(language);
        if (resolved == SyntaxLanguage.Plain)
        {
            return [new CodeSyntaxToken(CodeTokenKind.Plain, code)];
        }

        var cacheable = code.Length <= MaxCachedCodeLength;
        var cacheKey = (resolved, code);
        if (cacheable && Cache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var tokens = new List<CodeSyntaxToken>(Math.Min(code.Length / 4 + 8, 512));
        var buffer = new TokenBuffer(code, tokens);
        switch (resolved)
        {
            case SyntaxLanguage.CSharp:
            case SyntaxLanguage.TypeScript:
            case SyntaxLanguage.Go:
            case SyntaxLanguage.Rust:
                TokenizeCode(code, resolved, ref buffer);
                break;
            case SyntaxLanguage.Json:
                TokenizeJson(code, 0, ref buffer);
                break;
            case SyntaxLanguage.Shell:
                TokenizeShell(code, ref buffer);
                break;
            case SyntaxLanguage.Http:
                TokenizeHttp(code, ref buffer);
                break;
            case SyntaxLanguage.Markup:
                TokenizeMarkup(code, ref buffer);
                break;
            default:
                buffer.Add(CodeTokenKind.Plain, 0, code.Length);
                break;
        }

        buffer.FlushPlain();
        IReadOnlyList<CodeSyntaxToken> result = tokens.ToArray();
        if (cacheable)
        {
            if (Cache.Count >= MaxCacheEntries)
            {
                Cache.Clear();
            }

            Cache.TryAdd(cacheKey, result);
        }

        return result;
    }

    private ref struct TokenBuffer(string code, List<CodeSyntaxToken> tokens)
    {
        private int plainStart = -1;
        private int plainEnd = -1;

        public void Add(CodeTokenKind kind, int start, int end)
        {
            if (end <= start)
            {
                return;
            }

            if (kind == CodeTokenKind.Plain)
            {
                if (plainStart < 0)
                {
                    plainStart = start;
                    plainEnd = end;
                    return;
                }

                if (plainEnd == start)
                {
                    plainEnd = end;
                    return;
                }

                FlushPlain();
                plainStart = start;
                plainEnd = end;
                return;
            }

            FlushPlain();
            tokens.Add(new CodeSyntaxToken(kind, code[start..end]));
        }

        public void FlushPlain()
        {
            if (plainStart >= 0 && plainEnd > plainStart)
            {
                tokens.Add(new CodeSyntaxToken(CodeTokenKind.Plain, code[plainStart..plainEnd]));
            }

            plainStart = -1;
            plainEnd = -1;
        }
    }

    private static void TokenizeCode(string code, SyntaxLanguage language, ref TokenBuffer tokens)
    {
        var keywords = KeywordsFor(language);
        var i = 0;
        var length = code.Length;

        while (i < length)
        {
            var ch = code[i];

            if (ch == '/' && i + 1 < length && code[i + 1] == '/')
            {
                var start = i;
                i += 2;
                while (i < length && code[i] != '\n')
                {
                    i++;
                }

                tokens.Add(CodeTokenKind.Comment, start, i);
                continue;
            }

            if (ch == '/' && i + 1 < length && code[i + 1] == '*')
            {
                var start = i;
                i += 2;
                while (i + 1 < length && !(code[i] == '*' && code[i + 1] == '/'))
                {
                    i++;
                }

                i = Math.Min(i + 2, length);
                tokens.Add(CodeTokenKind.Comment, start, i);
                continue;
            }

            if (language == SyntaxLanguage.CSharp && TryReadCSharpString(code, ref i, ref tokens))
            {
                continue;
            }

            if (language == SyntaxLanguage.Rust && TryReadRustStringOrLifetime(code, ref i, ref tokens))
            {
                continue;
            }

            if (ch == '"' || (ch == '\'' && language != SyntaxLanguage.Rust) || (ch == '`' && language is SyntaxLanguage.TypeScript or SyntaxLanguage.Go))
            {
                var start = i;
                i = ScanQuoted(code, i, ch, allowEscape: !(ch == '`' && language == SyntaxLanguage.Go));
                tokens.Add(CodeTokenKind.StringLiteral, start, i);
                continue;
            }

            if (char.IsAsciiDigit(ch) && (i == 0 || !IsIdentPart(code[i - 1])))
            {
                var start = i;
                i = ScanNumber(code, i);
                tokens.Add(CodeTokenKind.Number, start, i);
                continue;
            }

            if (IsIdentStart(ch))
            {
                var start = i;
                i++;
                while (i < length && IsIdentPart(code[i]))
                {
                    i++;
                }

                var word = code[start..i];
                if (language == SyntaxLanguage.Rust && i < length && code[i] == '!')
                {
                    i++;
                    tokens.Add(CodeTokenKind.Function, start, i);
                    continue;
                }

                var kind = ClassifyIdentifier(code, start, i, word, language, keywords);
                tokens.Add(kind, start, i);
                continue;
            }

            var plainStart = i;
            i++;
            tokens.Add(CodeTokenKind.Plain, plainStart, i);
        }
    }

    private static CodeTokenKind ClassifyIdentifier(
        string code,
        int start,
        int end,
        string word,
        SyntaxLanguage language,
        HashSet<string> keywords)
    {
        if (keywords.Contains(word))
        {
            return CodeTokenKind.Keyword;
        }

        var next = SkipSpaces(code, end);
        var followedByCall = next < code.Length && code[next] == '(';
        if (!followedByCall && language is SyntaxLanguage.CSharp or SyntaxLanguage.TypeScript && next < code.Length && code[next] == '<')
        {
            var closed = FindClosingAngle(code, next);
            if (closed > 0 && closed + 1 < code.Length && code[closed + 1] == '(')
            {
                followedByCall = true;
            }
        }
        else if (!followedByCall && language == SyntaxLanguage.Go && next < code.Length && code[next] == '[')
        {
            var closed = FindClosingBracket(code, next);
            if (closed > 0 && closed + 1 < code.Length && code[closed + 1] == '(')
            {
                followedByCall = true;
            }
        }
        else if (!followedByCall && language == SyntaxLanguage.Rust && next + 2 < code.Length && code[next] == ':' && code[next + 1] == ':' && code[next + 2] == '<')
        {
            var closed = FindClosingAngle(code, next + 2);
            if (closed > 0 && closed + 1 < code.Length && code[closed + 1] == '(')
            {
                followedByCall = true;
            }
        }

        var isPascal = word.Length > 0 && char.IsAsciiLetterUpper(word[0]) && !IsAllUpper(word);
        var precededByNew = PrecededByWord(code, start, "new");

        if (followedByCall)
        {
            if (precededByNew && isPascal)
            {
                return CodeTokenKind.Type;
            }

            if (language == SyntaxLanguage.Rust && isPascal && (word is "Some" or "Ok" or "Err"))
            {
                return CodeTokenKind.Type;
            }

            return CodeTokenKind.Function;
        }

        if (isPascal)
        {
            return CodeTokenKind.Type;
        }

        return CodeTokenKind.Plain;
    }

    private static bool TryReadCSharpString(string code, ref int i, ref TokenBuffer tokens)
    {
        var start = i;
        var pos = i;
        var hasDollar = false;
        var hasAt = false;

        while (pos < code.Length && (code[pos] == '$' || code[pos] == '@'))
        {
            if (code[pos] == '$')
            {
                hasDollar = true;
            }
            else
            {
                hasAt = true;
            }

            pos++;
        }

        if (pos >= code.Length || code[pos] != '"')
        {
            return false;
        }

        if (!hasAt && pos + 2 < code.Length && code[pos + 1] == '"' && code[pos + 2] == '"')
        {
            var quoteCount = 0;
            while (pos + quoteCount < code.Length && code[pos + quoteCount] == '"')
            {
                quoteCount++;
            }

            pos += quoteCount;
            while (pos < code.Length)
            {
                if (code[pos] == '"')
                {
                    var run = 0;
                    while (pos + run < code.Length && code[pos + run] == '"')
                    {
                        run++;
                    }

                    pos += run;
                    if (run >= quoteCount)
                    {
                        break;
                    }
                }
                else
                {
                    pos++;
                }
            }

            i = pos;
            tokens.Add(CodeTokenKind.StringLiteral, start, i);
            return true;
        }

        if (hasAt)
        {
            pos++;
            while (pos < code.Length)
            {
                if (code[pos] == '"')
                {
                    if (pos + 1 < code.Length && code[pos + 1] == '"')
                    {
                        pos += 2;
                        continue;
                    }

                    pos++;
                    break;
                }

                pos++;
            }

            i = pos;
            tokens.Add(CodeTokenKind.StringLiteral, start, i);
            return true;
        }

        if (hasDollar)
        {
            i = ScanQuoted(code, pos, '"', allowEscape: true);
            tokens.Add(CodeTokenKind.StringLiteral, start, i);
            return true;
        }

        return false;
    }

    private static bool TryReadRustStringOrLifetime(string code, ref int i, ref TokenBuffer tokens)
    {
        var ch = code[i];
        if (ch == 'r' && (i == 0 || !IsIdentPart(code[i - 1])))
        {
            var pos = i + 1;
            var hashes = 0;
            while (pos < code.Length && code[pos] == '#')
            {
                hashes++;
                pos++;
            }

            if (pos < code.Length && code[pos] == '"')
            {
                var start = i;
                pos++;
                while (pos < code.Length)
                {
                    if (code[pos] == '"')
                    {
                        pos++;
                        var matched = 0;
                        while (matched < hashes && pos + matched < code.Length && code[pos + matched] == '#')
                        {
                            matched++;
                        }

                        if (matched == hashes)
                        {
                            pos += hashes;
                            break;
                        }
                    }
                    else
                    {
                        pos++;
                    }
                }

                i = pos;
                tokens.Add(CodeTokenKind.StringLiteral, start, i);
                return true;
            }
        }

        if (ch == '\'')
        {
            var start = i;
            if (i + 2 < code.Length && code[i + 1] == '\\')
            {
                var end = ScanQuoted(code, i, '\'', allowEscape: true);
                i = end;
                tokens.Add(CodeTokenKind.StringLiteral, start, i);
                return true;
            }

            if (i + 2 < code.Length && code[i + 2] == '\'' && code[i + 1] != '\'')
            {
                i += 3;
                tokens.Add(CodeTokenKind.StringLiteral, start, i);
                return true;
            }

            if (i + 1 < code.Length && IsIdentStart(code[i + 1]))
            {
                i += 2;
                while (i < code.Length && IsIdentPart(code[i]))
                {
                    i++;
                }

                tokens.Add(CodeTokenKind.Type, start, i);
                return true;
            }
        }

        return false;
    }

    private static int ScanQuoted(string code, int start, char quote, bool allowEscape)
    {
        var i = start + 1;
        while (i < code.Length)
        {
            var ch = code[i];
            if (allowEscape && ch == '\\')
            {
                i += Math.Min(2, code.Length - i);
                continue;
            }

            i++;
            if (ch == quote)
            {
                break;
            }
        }

        return i;
    }

    private static int ScanNumber(string code, int start)
    {
        var i = start;
        if (i + 1 < code.Length && code[i] == '0' && code[i + 1] is 'x' or 'X' or 'b' or 'B' or 'o' or 'O')
        {
            i += 2;
            while (i < code.Length && (char.IsAsciiHexDigit(code[i]) || code[i] == '_'))
            {
                i++;
            }

            return i;
        }

        while (i < code.Length && (char.IsAsciiDigit(code[i]) || code[i] == '_'))
        {
            i++;
        }

        if (i + 1 < code.Length && code[i] == '.' && char.IsAsciiDigit(code[i + 1]))
        {
            i++;
            while (i < code.Length && (char.IsAsciiDigit(code[i]) || code[i] == '_'))
            {
                i++;
            }
        }

        if (i < code.Length && code[i] is 'e' or 'E')
        {
            var exp = i + 1;
            if (exp < code.Length && code[exp] is '+' or '-')
            {
                exp++;
            }

            if (exp < code.Length && char.IsAsciiDigit(code[exp]))
            {
                i = exp + 1;
                while (i < code.Length && (char.IsAsciiDigit(code[i]) || code[i] == '_'))
                {
                    i++;
                }
            }
        }

        while (i < code.Length && char.IsAsciiLetterOrDigit(code[i]))
        {
            i++;
        }

        return i;
    }

    private static bool IsIdentStart(char ch) => char.IsAsciiLetter(ch) || ch == '_' || ch == '$';

    private static bool IsIdentPart(char ch) => char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '$';

    private static bool IsAllUpper(string word)
    {
        var hasLetter = false;
        foreach (var ch in word)
        {
            if (char.IsAsciiLetterLower(ch))
            {
                return false;
            }

            if (char.IsAsciiLetterUpper(ch))
            {
                hasLetter = true;
            }
        }

        return hasLetter && word.Length > 1;
    }

    private static int SkipSpaces(string code, int index)
    {
        while (index < code.Length && (code[index] == ' ' || code[index] == '\t'))
        {
            index++;
        }

        return index;
    }

    private static int SkipWhitespace(string code, int index)
    {
        while (index < code.Length && char.IsWhiteSpace(code[index]))
        {
            index++;
        }

        return index;
    }

    private static bool PrecededByWord(string code, int start, string word)
    {
        var end = start - 1;
        while (end >= 0 && (code[end] == ' ' || code[end] == '\t'))
        {
            end--;
        }

        var wordStart = end - word.Length + 1;
        if (wordStart < 0)
        {
            return false;
        }

        if (wordStart > 0 && IsIdentPart(code[wordStart - 1]))
        {
            return false;
        }

        return code.AsSpan(wordStart, word.Length).SequenceEqual(word.AsSpan());
    }

    private static int FindClosingAngle(string code, int start)
    {
        var depth = 0;
        var limit = Math.Min(code.Length, start + 96);
        for (var i = start; i < limit; i++)
        {
            var ch = code[i];
            if (ch == '\n' || ch == ';')
            {
                return -1;
            }

            if (ch == '<')
            {
                depth++;
            }
            else if (ch == '>')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static int FindClosingBracket(string code, int start)
    {
        var depth = 0;
        var limit = Math.Min(code.Length, start + 96);
        for (var i = start; i < limit; i++)
        {
            var ch = code[i];
            if (ch == '\n' || ch == ';')
            {
                return -1;
            }

            if (ch == '[')
            {
                depth++;
            }
            else if (ch == ']')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }
}
