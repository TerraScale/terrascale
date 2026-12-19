namespace TerraScale.Ui.Runtime;

public static partial class CodeSyntaxTokenizer
{
    private static void TokenizeJson(string code, int startIndex, ref TokenBuffer tokens)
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

                tokens.Add(CodeTokenKind.Comment, start, i);
                continue;
            }

            if (ch == '"')
            {
                var start = i;
                i = ScanQuoted(code, i, '"', allowEscape: true);
                var next = SkipWhitespace(code, i);
                var kind = next < length && code[next] == ':' ? CodeTokenKind.Type : CodeTokenKind.StringLiteral;
                tokens.Add(kind, start, i);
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
                tokens.Add(CodeTokenKind.Number, start, i);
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
                tokens.Add(kind, start, i);
                continue;
            }

            var plainStart = i;
            i++;
            tokens.Add(CodeTokenKind.Plain, plainStart, i);
        }
    }

    private static void TokenizeShell(string code, ref TokenBuffer tokens)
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
                tokens.Add(CodeTokenKind.Plain, i, i + 1);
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

                tokens.Add(CodeTokenKind.Plain, start, i);
                continue;
            }

            if (ch == '#' && (i == 0 || code[i - 1] is ' ' or '\t' or '\n' or '\r'))
            {
                var start = i;
                while (i < length && code[i] != '\n')
                {
                    i++;
                }

                tokens.Add(CodeTokenKind.Comment, start, i);
                continue;
            }

            if (ch is '"' or '\'')
            {
                var start = i;
                i = ScanQuoted(code, i, ch, allowEscape: ch == '"');
                tokens.Add(CodeTokenKind.StringLiteral, start, i);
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

                tokens.Add(CodeTokenKind.Type, start, i);
                expectCommand = false;
                continue;
            }

            if (ch is '|' or ';' || (ch == '&' && i + 1 < length && code[i + 1] == '&'))
            {
                var start = i;
                i += ch == '&' || (ch == '|' && i + 1 < length && code[i + 1] == '|') ? 2 : 1;
                tokens.Add(CodeTokenKind.Plain, start, i);
                expectCommand = true;
                continue;
            }

            if (ch == '\\' && i + 1 < length && code[i + 1] is '\n' or '\r')
            {
                tokens.Add(CodeTokenKind.Plain, i, i + 1);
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

                tokens.Add(CodeTokenKind.Type, start, i);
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
                    tokens.Add(CodeTokenKind.Type, start, start + eq);
                    tokens.Add(CodeTokenKind.Plain, start + eq, start + eq + 1);
                    tokens.Add(CodeTokenKind.StringLiteral, start + eq + 1, i);
                }
                else
                {
                    tokens.Add(CodeTokenKind.Keyword, start, i);
                    expectCommand = word is "sudo" or "env" or "export";
                }

                continue;
            }

            if (char.IsAsciiDigit(ch) && (i == 0 || code[i - 1] is ' ' or '\t' or '='))
            {
                var start = i;
                var end = ScanShellNumber(code, i);
                if (end == length || code[end] is ' ' or '\t' or '\n' or '\r' or ';' or '|')
                {
                    i = end;
                    tokens.Add(CodeTokenKind.Number, start, i);
                    continue;
                }

                var wordEnd = i;
                while (wordEnd < length && !char.IsWhiteSpace(code[wordEnd]) && code[wordEnd] is not ('|' or ';' or '&' or '\'' or '"'))
                {
                    wordEnd++;
                }

                i = wordEnd;
                tokens.Add(CodeTokenKind.Plain, start, i);
                continue;
            }

            var plainStart = i;
            i++;
            tokens.Add(CodeTokenKind.Plain, plainStart, i);
        }
    }

    private static int ScanShellNumber(string code, int index)
    {
        var i = index;
        while (i < code.Length && char.IsAsciiDigit(code[i]))
        {
            i++;
        }

        if (i < code.Length && code[i] == '.' && i + 1 < code.Length && char.IsAsciiDigit(code[i + 1]))
        {
            i++;
            while (i < code.Length && char.IsAsciiDigit(code[i]))
            {
                i++;
            }
        }

        return i;
    }

    private static void TokenizeHttp(string code, ref TokenBuffer tokens)
    {
        var i = 0;
        var length = code.Length;
        var inBody = false;

        while (i < length)
        {
            if (inBody)
            {
                TokenizeJson(code, i, ref tokens);
                return;
            }

            var lineStart = i;
            var lineEnd = code.IndexOf('\n', i);
            var nextLine = lineEnd < 0 ? length : lineEnd + 1;
            var contentEnd = lineEnd < 0 ? length : (lineEnd > lineStart && code[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd);

            if (contentEnd == lineStart)
            {
                tokens.Add(CodeTokenKind.Plain, lineStart, nextLine);
                i = nextLine;
                inBody = true;
                continue;
            }

            var firstNonSpace = SkipSpaces(code, lineStart);
            if (firstNonSpace < contentEnd && code[firstNonSpace] is '{' or '[')
            {
                TokenizeJson(code, lineStart, ref tokens);
                return;
            }

            TokenizeHttpLine(code, lineStart, contentEnd, ref tokens);
            tokens.Add(CodeTokenKind.Plain, contentEnd, nextLine);
            i = nextLine;
        }
    }

    private static void TokenizeHttpLine(string code, int start, int end, ref TokenBuffer tokens)
    {
        var space = code.IndexOf(' ', start, end - start);
        if (space > start)
        {
            var first = code[start..space];
            if (HttpMethods.Contains(first))
            {
                tokens.Add(CodeTokenKind.Keyword, start, space);
                var httpIndex = code.IndexOf(" HTTP/", space, end - space, StringComparison.Ordinal);
                if (httpIndex >= 0)
                {
                    tokens.Add(CodeTokenKind.StringLiteral, space, httpIndex);
                    tokens.Add(CodeTokenKind.Plain, httpIndex, httpIndex + 1);
                    tokens.Add(CodeTokenKind.Keyword, httpIndex + 1, end);
                }
                else
                {
                    tokens.Add(CodeTokenKind.StringLiteral, space, end);
                }

                return;
            }

            if (first.StartsWith("HTTP/", StringComparison.Ordinal))
            {
                tokens.Add(CodeTokenKind.Keyword, start, space);
                var statusStart = SkipSpaces(code, space);
                var statusEnd = statusStart;
                while (statusEnd < end && char.IsAsciiDigit(code[statusEnd]))
                {
                    statusEnd++;
                }

                tokens.Add(CodeTokenKind.Plain, space, statusStart);
                tokens.Add(CodeTokenKind.Number, statusStart, statusEnd);
                tokens.Add(CodeTokenKind.Plain, statusEnd, end);
                return;
            }
        }

        var colon = code.IndexOf(':', start, end - start);
        if (colon > start)
        {
            tokens.Add(CodeTokenKind.Type, start, colon);
            tokens.Add(CodeTokenKind.Plain, colon, colon + 1);
            var valStart = SkipSpaces(code, colon + 1);
            tokens.Add(CodeTokenKind.Plain, colon + 1, valStart);
            tokens.Add(CodeTokenKind.StringLiteral, valStart, end);
            return;
        }

        tokens.Add(CodeTokenKind.Plain, start, end);
    }

    private static void TokenizeMarkup(string code, ref TokenBuffer tokens)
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
                tokens.Add(CodeTokenKind.Comment, start, i);
                continue;
            }

            if (code[i] == '<')
            {
                tokens.Add(CodeTokenKind.Plain, i, i + 1);
                i++;
                if (i < length && code[i] is '/' or '!' or '?')
                {
                    tokens.Add(CodeTokenKind.Plain, i, i + 1);
                    i++;
                }

                var tagStart = i;
                while (i < length && (char.IsAsciiLetterOrDigit(code[i]) || code[i] is '-' or ':' or '_' or '.'))
                {
                    i++;
                }

                tokens.Add(CodeTokenKind.Keyword, tagStart, i);

                while (i < length && code[i] != '>')
                {
                    var ch = code[i];
                    if (ch is '"' or '\'')
                    {
                        var strStart = i;
                        i = ScanQuoted(code, i, ch, allowEscape: false);
                        tokens.Add(CodeTokenKind.StringLiteral, strStart, i);
                        continue;
                    }

                    if (char.IsAsciiLetter(ch) || ch is '_' or ':')
                    {
                        var attrStart = i;
                        while (i < length && (char.IsAsciiLetterOrDigit(code[i]) || code[i] is '-' or ':' or '_' or '.'))
                        {
                            i++;
                        }

                        tokens.Add(CodeTokenKind.Type, attrStart, i);
                        continue;
                    }

                    tokens.Add(CodeTokenKind.Plain, i, i + 1);
                    i++;
                }

                if (i < length && code[i] == '>')
                {
                    tokens.Add(CodeTokenKind.Plain, i, i + 1);
                    i++;
                }

                continue;
            }

            var textStart = i;
            while (i < length && code[i] != '<')
            {
                i++;
            }

            tokens.Add(CodeTokenKind.Plain, textStart, i);
        }
    }
}
