namespace TerraScale.Engine.Query;

internal static class WordForms
{
    private const int MaxForms = 24;

    public static IReadOnlyCollection<string> Expand(string word, IReadOnlyList<SearchLanguage> languages)
    {
        var folded = Fold(word);
        var forms = new HashSet<string>(StringComparer.Ordinal);
        if (folded.Length < 3 || !folded.All(char.IsAsciiLetterLower)) { return forms; }
        for (var i = 0; i < languages.Count; i++)
        {
            switch (languages[i])
            {
                case SearchLanguage.Pt: AddPortuguese(folded, forms); break;
                case SearchLanguage.En: AddEnglish(folded, forms); break;
            }
        }
        forms.RemoveWhere(form => form.Length < 2 || form.StartsWith(folded, StringComparison.Ordinal));
        return forms.Count <= MaxForms ? forms : [.. forms.Take(MaxForms)];
    }

    private static void AddPortuguese(string word, HashSet<string> forms)
    {
        var bases = new HashSet<string>(StringComparer.Ordinal) { word };
        if (word.Length >= 4)
        {
            if (Cut(word, "oes") is { } oes) { bases.Add(oes + "ao"); }
            else if (Cut(word, "aes") is { } aes) { bases.Add(aes + "ao"); }
            else if (Cut(word, "ais") is { } ais) { bases.Add(ais + "al"); }
            else if (Cut(word, "eis") is { } eis) { bases.Add(eis + "el"); bases.Add(eis + "il"); }
            else if (Cut(word, "ois") is { } ois) { bases.Add(ois + "ol"); }
            else if (Cut(word, "uis") is { } uis) { bases.Add(uis + "ul"); }
            else if (Cut(word, "ns") is { } ns) { bases.Add(ns + "m"); }
            else if (Cut(word, "is") is { } plainIs) { bases.Add(plainIs + "il"); }
            if (word.EndsWith("res", StringComparison.Ordinal) || word.EndsWith("zes", StringComparison.Ordinal) || word.EndsWith("ses", StringComparison.Ordinal))
            {
                bases.Add(word[..^2]);
            }
            if (word[^1] == 's' && IsVowel(word[^2])) { bases.Add(word[..^1]); }
        }
        foreach (var singular in bases.ToArray())
        {
            if (singular.Length >= 6 && singular[^1] is 'o' or 'a' && !singular.EndsWith("ao", StringComparison.Ordinal))
            {
                bases.Add(singular[..^1] + (singular[^1] == 'o' ? 'a' : 'o'));
            }
        }
        foreach (var singular in bases)
        {
            forms.Add(singular);
            AddPortuguesePlurals(singular, forms);
        }
    }

    private static void AddPortuguesePlurals(string word, HashSet<string> forms)
    {
        if (word.Length < 3) { return; }
        if (Cut(word, "ao") is { } ao) { forms.Add(ao + "oes"); forms.Add(ao + "aes"); forms.Add(word + "s"); return; }
        if (Cut(word, "al") is { } al) { forms.Add(al + "ais"); return; }
        if (Cut(word, "el") is { } el) { forms.Add(el + "eis"); return; }
        if (Cut(word, "il") is { } il) { forms.Add(il + "is"); forms.Add(il + "eis"); return; }
        if (Cut(word, "ol") is { } ol) { forms.Add(ol + "ois"); return; }
        if (Cut(word, "ul") is { } ul) { forms.Add(ul + "uis"); return; }
        if (word[^1] == 'm') { forms.Add(word[..^1] + "ns"); return; }
        if (word[^1] is 'r' or 'z') { forms.Add(word + "es"); return; }
        if (IsVowel(word[^1])) { forms.Add(word + "s"); }
    }

    private static void AddEnglish(string word, HashSet<string> forms)
    {
        var bases = new HashSet<string>(StringComparer.Ordinal) { word };
        if (word.Length >= 4)
        {
            if (Cut(word, "ies") is { } ies) { bases.Add(ies + "y"); }
            else if (Cut(word, "ied") is { } ied) { bases.Add(ied + "y"); }
            else if (word[^1] == 's' && word[^2] is not ('s' or 'u' or 'i'))
            {
                bases.Add(word[..^1]);
                if (Cut(word, "es") is { } es && TakesEs(es)) { bases.Add(es); }
            }
            if (Cut(word, "ing") is { } ing) { AddStem(ing, bases); }
            else if (Cut(word, "ed") is { } ed) { AddStem(ed, bases); }
        }
        foreach (var stem in bases)
        {
            forms.Add(stem);
            AddEnglishInflections(stem, forms);
        }
    }

    private static void AddStem(string stem, HashSet<string> bases)
    {
        if (stem.Length < 2 || !stem.Any(static c => IsVowel(c) || c == 'y')) { return; }
        bases.Add(stem);
        bases.Add(stem + "e");
        if (stem.Length >= 4 && stem[^1] == stem[^2] && stem[^1] is not ('l' or 's' or 'z')) { bases.Add(stem[..^1]); }
    }

    private static void AddEnglishInflections(string word, HashSet<string> forms)
    {
        if (word.Length < 3) { return; }
        var last = word[^1];
        if (last == 'y' && !IsVowel(word[^2])) { forms.Add(word[..^1] + "ies"); forms.Add(word[..^1] + "ied"); forms.Add(word + "ing"); return; }
        if (last == 'e') { forms.Add(word + "s"); forms.Add(word + "d"); forms.Add(word[..^1] + "ing"); return; }
        forms.Add(word + (TakesEs(word) ? "es" : "s"));
        forms.Add(word + "ed");
        forms.Add(word + "ing");
        if (word.Length <= 4 && !IsVowel(last) && last is not ('w' or 'x' or 'y') && IsVowel(word[^2]) && !IsVowel(word[^3]))
        {
            forms.Add(word + last + "ed");
            forms.Add(word + last + "ing");
        }
    }

    private static bool TakesEs(string stem) =>
        stem.Length >= 2 && (stem[^1] is 's' or 'x' or 'z' || stem.EndsWith("ch", StringComparison.Ordinal) || stem.EndsWith("sh", StringComparison.Ordinal));

    private static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u';

    private static string? Cut(string word, string suffix) =>
        word.Length > suffix.Length && word.EndsWith(suffix, StringComparison.Ordinal) ? word[..^suffix.Length] : null;

    private static string Fold(string word) =>
        string.Create(word.Length, word, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = char.ToLowerInvariant(source[i]) switch
                {
                    'á' or 'à' or 'â' or 'ã' or 'ä' => 'a',
                    'é' or 'è' or 'ê' or 'ë' => 'e',
                    'í' or 'ì' or 'î' or 'ï' => 'i',
                    'ó' or 'ò' or 'ô' or 'õ' or 'ö' => 'o',
                    'ú' or 'ù' or 'û' or 'ü' => 'u',
                    'ç' => 'c',
                    'ñ' => 'n',
                    var other => other,
                };
            }
        });
}
