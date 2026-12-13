namespace TerraScale.Ui.Runtime;

public static partial class CodeSyntaxTokenizer
{
    private static void TokenizeJson(string code, int startIndex, List<CodeSyntaxToken> tokens)
    {
        var i = startIndex;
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

                Add(tokens, CodeTokenKind.Comment, code, start, i);
                continue;
            }

            if (ch == '"')
            {
                var start = i;
                i = ScanQuoted(code, i, '"', allowEscape: true);
                var next = SkipWhitespace(code, i);
                var kind = next < length && code[next] == ':' ? CodeTokenKind.Type : CodeTokenKind.StringLiteral;
                Add(tokens, kind, code, start, i);
                continue;
            }

            if ((ch == '-' && i + 1 < length && char.IsAsciiDigit(code[i + 1])) || char.IsAsciiDigit(ch))
            {
                var start = i;
                if (ch == '-')
                {
                    i++;
                }

                i = ScanNumber(code, i);
                Add(tokens, CodeTokenKind.Number, code, start, i);
                continue;
            }

            if (char.IsAsciiLetter(ch))
            {
                var start = i;
                while (i < length && char.IsAsciiLetter(code[i]))
                {
                    i++;
                }

                var word = code[start..i];
                var kind = word is "true" or "false" or "null" ? CodeTokenKind.Keyword : CodeTokenKind.Plain;
                Add(tokens, kind, code, start, i);
                continue;
            }

            var plainStart = i;
            i++;
            Add(tokens, CodeTokenKind.Plain, code, plainStart, i);
        }
    }

    private static void TokenizeShell(string code, List<CodeSyntaxToken> tokens)
    {
        var i = 0;
        var length = code.Length;
        var expectCommand = true;

        while (i < length)
        {
            var ch = code[i];

            if (ch == '\n' || ch == '\r')
            {
                var prevWasContinuation = i > 0 && code[i - 1] == '\\';
                Add(tokens, CodeTokenKind.Plain, code, i, i + 1);
                i++;
                if (!prevWasContinuation)
                {
                    expectCommand = true;
                }

                continue;
            }

            if (ch == ' ' || ch == '\t')
            {
                var start = i;
                while (i < length && (code[i] == ' ' || code[i] == '\t'))
                {
                    i++;
                }

                Add(tokens, CodeTokenKind.Plain, code, start, i);
                continue;
            }

            if (ch == '#' && (i == 0 || code[i - 1] is ' ' or '\t' or '\n' or '\r'))
            {
                var start = i;
                while (i < length && code[i] != '\n')
                {
                    i++;
                }

                Add(tokens, CodeTokenKind.Comment, code, start, i);
                continue;
            }

            if (ch is '"' or '\'')
            {
                var start = i;
                i = ScanQuoted(code, i, ch, allowEscape: ch == '"');
                Add(tokens, CodeTokenKind.StringLiteral, code, start, i);
                expectCommand = false;
                continue;
            }

            if (ch == '$' && i + 1 < length && (code[i + 1] == '{' || IsIdentStart(code[i + 1])))
            {
                var start = i;
                i++;
                if (code[i] == '{')
                {
                    i++;
                    while (i < length && code[i] != '}' && code[i] != '\n')
                    {
                        i++;
                    }

                    if (i < length && code[i] == '}')
                    {
                        i++;
                    }
                }
                else
                {
                    while (i < length && IsIdentPart(code[i]))
                    {
                        i++;
                    }
                }

                Add(tokens, CodeTokenKind.Type, code, start, i);
                expectCommand = false;
                continue;
            }

            if (ch is '|' or ';' || (ch == '&' && i + 1 < length && code[i + 1] == '&'))
            {
                var start = i;
                i += ch == '&' || (ch == '|' && i + 1 < length && code[i + 1] == '|') ? 2 : 1;
                Add(tokens, CodeTokenKind.Plain, code, start, i);
                expectCommand = true;
                continue;
            }

            if (ch == '\\' && i + 1 < length && code[i + 1] is '\n' or '\r')
            {
                Add(tokens, CodeTokenKind.Plain, code, i, i + 1);
                i++;
                continue;
            }

            if (ch == '-' && (i == 0 || code[i - 1] is ' ' or '\t' or '\n'))
            {
                var start = i;
                i++;
                while (i < length && (char.IsAsciiLetterOrDigit(code[i]) || code[i] is '-' or '_'))
                {
                    i++;
                }

                Add(tokens, CodeTokenKind.Type, code, start, i);
                expectCommand = false;
                continue;
            }

            if (expectCommand)
            {
                var start = i;
                while (i < length && !char.IsWhiteSpace(code[i]) && code[i] is not ('|' or ';' or '&' or '\'' or '"'))
                {
                    i++;
                }

                var word = code[start..i];
                var eq = word.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0 && IsIdentStart(word[0]))
                {
                    Add(tokens, CodeTokenKind.Type, code, start, start + eq);
                    Add(tokens, CodeTokenKind.Plain, code, start + eq, start + eq + 1);
                    Add(tokens, CodeTokenKind.StringLiteral, code, start + eq + 1, i);
                }
                else
                {
                    Add(tokens, CodeTokenKind.Keyword, code, start, i);
                    expectCommand = word is "sudo" or "env" or "export";
                }

                continue;
            }

            if (char.IsAsciiDigit(ch) && (i == 0 || code[i - 1] is ' ' or '\t' or '='))
            {
                var start = i;
                var end = ScanNumber(code, i);
                if (end == length || code[end] is ' ' or '\t' or '\n' or '\r' or ';' or '|')
                {
                    i = end;
                    Add(tokens, CodeTokenKind.Number, code, start, i);
                    continue;
                }
            }

            var plainStart = i;
            i++;
            Add(tokens, CodeTokenKind.Plain, code, plainStart, i);
        }
    }

    private static void TokenizeHttp(string code, List<CodeSyntaxToken> tokens)
    {
        var i = 0;
        var length = code.Length;
        var inBody = false;

        while (i < length)
        {
            if (inBody)
            {
                TokenizeJson(code, i, tokens);
                return;
            }

            var lineStart = i;
            var lineEnd = code.IndexOf('\n', i);
            var nextLine = lineEnd < 0 ? length : lineEnd + 1;
            var contentEnd = lineEnd < 0 ? length : (lineEnd > lineStart && code[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd);

            if (contentEnd == lineStart)
            {
                Add(tokens, CodeTokenKind.Plain, code, lineStart, nextLine);
                i = nextLine;
                inBody = true;
                continue;
            }

            var firstNonSpace = SkipSpaces(code, lineStart);
            if (firstNonSpace < contentEnd && code[firstNonSpace] is '{' or '[')
            {
                TokenizeJson(code, lineStart, tokens);
                return;
            }

            TokenizeHttpLine(code, lineStart, contentEnd, tokens);
            Add(tokens, CodeTokenKind.Plain, code, contentEnd, nextLine);
            i = nextLine;
        }
    }

    private static void TokenizeHttpLine(string code, int start, int end, List<CodeSyntaxToken> tokens)
    {
        var space = code.IndexOf(' ', start, end - start);
        if (space > start)
        {
            var first = code[start..space];
            if (HttpMethods.Contains(first))
            {
                Add(tokens, CodeTokenKind.Keyword, code, start, space);
                var httpIndex = code.IndexOf(" HTTP/", space, end - space, StringComparison.Ordinal);
                if (httpIndex >= 0)
                {
                    Add(tokens, CodeTokenKind.StringLiteral, code, space, httpIndex);
                    Add(tokens, CodeTokenKind.Plain, code, httpIndex, httpIndex + 1);
                    Add(tokens, CodeTokenKind.Keyword, code, httpIndex + 1, end);
                }
                else
                {
                    Add(tokens, CodeTokenKind.StringLiteral, code, space, end);
                }

                return;
            }

            if (first.StartsWith("HTTP/", StringComparison.Ordinal))
            {
                Add(tokens, CodeTokenKind.Keyword, code, start, space);
                var statusStart = SkipSpaces(code, space);
                var statusEnd = statusStart;
                while (statusEnd < end && char.IsAsciiDigit(code[statusEnd]))
                {
                    statusEnd++;
                }

                Add(tokens, CodeTokenKind.Plain, code, space, statusStart);
                Add(tokens, CodeTokenKind.Number, code, statusStart, statusEnd);
                Add(tokens, CodeTokenKind.Plain, code, statusEnd, end);
                return;
            }
        }

        var colon = code.IndexOf(':', start, end - start);
        if (colon > start)
        {
            Add(tokens, CodeTokenKind.Type, code, start, colon);
            Add(tokens, CodeTokenKind.Plain, code, colon, colon + 1);
            var valStart = SkipSpaces(code, colon + 1);
            Add(tokens, CodeTokenKind.Plain, code, colon + 1, valStart);
            Add(tokens, CodeTokenKind.StringLiteral, code, valStart, end);
            return;
        }

        Add(tokens, CodeTokenKind.Plain, code, start, end);
    }

    private static void TokenizeMarkup(string code, List<CodeSyntaxToken> tokens)
    {
        var i = 0;
        var length = code.Length;

        while (i < length)
        {
            if (code[i] == '<' && i + 3 < length && code[i + 1] == '!' && code[i + 2] == '-' && code[i + 3] == '-')
            {
                var start = i;
                var close = code.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = close < 0 ? length : close + 3;
                Add(tokens, CodeTokenKind.Comment, code, start, i);
                continue;
            }

            if (code[i] == '<')
            {
                Add(tokens, CodeTokenKind.Plain, code, i, i + 1);
                i++;
                if (i < length && code[i] is '/' or '!' or '?')
                {
                    Add(tokens, CodeTokenKind.Plain, code, i, i + 1);
                    i++;
                }

                var tagStart = i;
                while (i < length && (char.IsAsciiLetterOrDigit(code[i]) || code[i] is '-' or ':' or '_' or '.'))
                {
                    i++;
                }

                Add(tokens, CodeTokenKind.Keyword, code, tagStart, i);

                while (i < length && code[i] != '>')
                {
                    var ch = code[i];
                    if (ch is '"' or '\'')
                    {
                        var strStart = i;
                        i = ScanQuoted(code, i, ch, allowEscape: false);
                        Add(tokens, CodeTokenKind.StringLiteral, code, strStart, i);
                        continue;
                    }

                    if (char.IsAsciiLetter(ch) || ch is '_' or ':')
                    {
                        var attrStart = i;
                        while (i < length && (char.IsAsciiLetterOrDigit(code[i]) || code[i] is '-' or ':' or '_' or '.'))
                        {
                            i++;
                        }

                        Add(tokens, CodeTokenKind.Type, code, attrStart, i);
                        continue;
                    }

                    Add(tokens, CodeTokenKind.Plain, code, i, i + 1);
                    i++;
                }

                if (i < length && code[i] == '>')
                {
                    Add(tokens, CodeTokenKind.Plain, code, i, i + 1);
                    i++;
                }

                continue;
            }

            var textStart = i;
            while (i < length && code[i] != '<')
            {
                i++;
            }

            Add(tokens, CodeTokenKind.Plain, code, textStart, i);
        }
    }
}
