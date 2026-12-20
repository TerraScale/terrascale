using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Ui.Components.Apps;

namespace TerraScale.Hosting;

public static class AppValidation
{
    private const int MaxNodes = 1024;
    private const int MaxDepth = 16;
    private const int MaxNodeChars = 16 * 1024;
    private const string NameRule = "Use 1 to 63 lowercase ASCII letters, digits, hyphens or underscores, starting with a letter.";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly SearchValues<char> FieldChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_-");

    public static HostingResult Validate(AppReply reply, string method)
    {
        if (reply is null || reply.Partition is not null || reply.Query is not null || reply.ListUploads is not null || (reply.Page is null) == (reply.Body is null))
        {
            return HostingError.Invalid("Return exactly one page or body.");
        }

        if (reply.Status is not (200 or 201 or 202 or 400 or 401 or 403 or 404 or 409 or 422))
        {
            return HostingError.Invalid("Use status 200, 201, 202, 400, 401, 403, 404, 409 or 422.");
        }

        if (reply.Filename is { } name && (reply.Format != "text" || !TextFilename(name)
            || reply.Status != 200 || reply.Attachment is not null || reply.SaveFile is not null))
        {
            return HostingError.Invalid("Use a simple .txt, .csv, .tsv, .json or .ics filename for a text download.");
        }

        if (reply.SaveFile is { } export && (method != "POST" || reply.Status >= 400 || reply.State is not null
            || reply.Write is not null || !IsField(export.Folder) || !TextFilename(export.Name)
            || string.IsNullOrEmpty(export.Contents) || Encoding.UTF8.GetByteCount(export.Contents) > HostingLimits.MaxStateBytes))
        {
            return HostingError.Invalid("Save one text file of at most 128 KiB on a successful POST without other writes.");
        }

        if (reply.Attachment is { } file && (method is not ("GET" or "HEAD") || reply.Format != "text" || reply.Body != ""
            || reply.Status != 200 || !IsField(file.Folder) || !AppFiles.IsId(file.Id) || !AppFiles.IsId(file.Owner)))
        {
            return HostingError.Invalid("Request a valid uploaded file on a successful GET.");
        }

        if (reply.Writes is not null && (method != "POST" || reply.Status >= 400 || reply.Write is not null
            || reply.State is not null || reply.SaveFile is not null || reply.Attachment is not null
            || reply.Writes.Count is 0 or > AppDocumentStore.MaxWrites))
        {
            return HostingError.Invalid("A batch of database writes requires a successful POST without other writes.");
        }

        if (reply.Write is not null && (reply.State is not null || method != "POST" || reply.Status >= 400))
        {
            return HostingError.Invalid("A database write requires a successful POST without a state change.");
        }

        if (reply.State is { } state)
        {
            if (method != "POST" || reply.Status >= 400)
            {
                return HostingError.Invalid("Only a successful POST can return state.");
            }

            if (state.Count > 256)
            {
                return HostingError.Invalid("State can contain up to 256 entries.");
            }

            foreach (var (key, value) in state)
            {
                if (key.Length is < 1 or > 128 || value is null)
                {
                    return HostingError.Invalid("State requires keys of 1 to 128 characters and non-null string values.");
                }
            }

            if (JsonSerializer.SerializeToUtf8Bytes(state, HostingJson.Options).Length > HostingLimits.MaxStateBytes)
            {
                return HostingError.Invalid($"State JSON exceeds {HostingLimits.MaxStateBytes} bytes.");
            }
        }

        if (reply.Page is { } page)
        {
            return reply.Format is null ? ValidatePage(page) : HostingError.Invalid("Omit format for a page reply.");
        }

        if (reply.Format is not (null or "text" or "json"))
        {
            return HostingError.Invalid("Body format must be text or json.");
        }

        var body = reply.Body!;
        if (body.Length > HostingLimits.MaxResponseBytes || Encoding.UTF8.GetByteCount(body) > HostingLimits.MaxResponseBytes)
        {
            return HostingError.Invalid($"Response body exceeds {HostingLimits.MaxResponseBytes} bytes.");
        }

        if ((reply.Format == "json" || reply.Filename is { } filename && Path.GetExtension(filename) == ".json") && !IsJsonValue(body))
        {
            return HostingError.Invalid("A JSON body must contain one valid JSON value.");
        }

        return new HostingSuccess();
    }

    private static bool IsJsonValue(string body)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(StrictUtf8.GetMaxByteCount(body.Length));
        try
        {
            var reader = new Utf8JsonReader(buffer.AsSpan(0, StrictUtf8.GetBytes(body, buffer)));
            if (!reader.Read())
            {
                return false;
            }

            reader.Skip();
            return !reader.Read();
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool TextFilename(string name) =>
        AppFiles.IsName(name) && Path.GetExtension(name) is ".csv" or ".tsv" or ".txt" or ".json" or ".ics";

    public static bool IsPageUrl([NotNullWhen(true)] string? value)
    {
        if (value is not { Length: > 0 and <= 2048 } || value[0] != '/' || value.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        var pathEnd = value.AsSpan().IndexOfAny('?', '#');
        var pathLimit = pathEnd < 0 ? value.Length : pathEnd;
        for (var i = 1; i < value.Length; i++)
        {
            var c = value[i];
            if (c is '\\' or '#' or '"' or '<' or '>' or '{' or '}' or '|' or '^' or '`' || char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return false;
            }

            if (c == '%')
            {
                if (i + 2 >= value.Length || !char.IsAsciiHexDigit(value[i + 1]) || !char.IsAsciiHexDigit(value[i + 2]))
                {
                    return false;
                }

                if ((value[i + 1] == '0' && value[i + 2] == '0')
                    || (i < pathLimit && value[i + 1] == '5' && value[i + 2] is 'c' or 'C'))
                {
                    return false;
                }
            }
        }

        var pathPart = pathEnd < 0 ? value : value[..pathEnd];
        foreach (var segment in pathPart.Split('/'))
        {
            if (segment == ".." || string.Equals(segment, "%2e%2e", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, ".%2e", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, "%2e.", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsField([NotNullWhen(true)] string? value) =>
        value is { Length: >= 1 and <= 63 } && char.IsAsciiLetterLower(value[0])
        && !value.AsSpan().ContainsAnyExcept(FieldChars);

    private static HostingResult ValidatePage(AppPage page)
    {
        if (string.IsNullOrWhiteSpace(page.Title) || page.Title.Length > 256 || page.Children is null)
        {
            return HostingError.Invalid("A page needs a title of 1 to 256 characters and a children array.");
        }

        if (page.Brand?.Length > 128 || page.Description?.Length > 2048)
        {
            return HostingError.Invalid("Limit the page brand to 128 characters and description to 2048.");
        }

        if (page.Accent is not (null or "indigo" or "teal" or "amber" or "rose" or "blue" or "emerald"))
        {
            return HostingError.Invalid("Page accent must be indigo, teal, amber, rose, blue or emerald.");
        }

        if (page.Language is { } language && !IsLanguage(language))
        {
            return HostingError.Invalid("Use a language tag such as en or pt-BR.");
        }

        var count = 0;
        return ValidateNodes(page.Children, 1, ref count, null, false);
    }

    private static bool IsLanguage(string language)
    {
        if (language.Length is 0 or > 63)
        {
            return false;
        }

        var parts = language.Split('-');
        return parts[0].All(char.IsAsciiLetter)
            && parts.All(static part => part.Length is >= 1 and <= 8 && part.All(char.IsAsciiLetterOrDigit));
    }

    private static HostingResult ValidateNodes(IReadOnlyList<AppNode> nodes, int depth, ref int count, Form? form, bool inSelect)
    {
        if (depth > MaxDepth)
        {
            return HostingError.Invalid($"A page supports up to {MaxDepth} levels.");
        }

        foreach (var node in nodes)
        {
            if (++count > MaxNodes)
            {
                return HostingError.Invalid($"A page supports up to {MaxNodes} nodes.");
            }

            if (node is null || string.IsNullOrEmpty(node.Kind))
            {
                return HostingError.Invalid($"Node {count} must be an object with a kind.");
            }

            if (node.Kind == "sidebar" && (count != 1 || node.Children is not { Count: >= 2 }
                || node.Children.Any(child => child is not { Kind: "nav" })))
            {
                return HostingError.Invalid("Place a sidebar first with account navigation followed by at least one menu.");
            }

            if (NodeProblem(node, form, inSelect) is { } problem)
            {
                return HostingError.Invalid($"Node {count} {problem}");
            }

            if (node.Children is { Count: > 0 } children)
            {
                var parent = node.Kind == "form" ? new Form(node.Action!) : form;
                var error = ValidateNodes(children, depth + 1, ref count, parent, node.Kind == "select") switch
                {
                    HostingError failure => failure,
                    HostingSuccess => null,
                };
                if (error is not null)
                {
                    return error;
                }
            }
        }

        return new HostingSuccess();
    }

    private static string? NodeProblem(AppNode node, Form? form, bool inSelect)
    {
        var kind = node.Kind;
        var container = kind is "stack" or "row" or "grid" or "card" or "form" or "nav" or "details" or "tile" or "sidebar";
        var field = kind is "input" or "select" or "hidden" or "textarea";
        if (!container && !field && kind is not ("heading" or "text" or "badge" or "notice" or "metric" or "progress"
            or "link" or "files" or "uploads" or "audio" or "video" or "checkout" or "button" or "option"))
        {
            return "has an unknown kind.";
        }

        if (inSelect != (kind == "option"))
        {
            return "is misplaced. Select children must be options and options require a select parent.";
        }

        if (!container && kind != "select" && node.Children is { Count: > 0 })
        {
            return $"is a {kind} and cannot have children.";
        }

        if (node.Text?.Length > MaxNodeChars || node.Value?.Length > MaxNodeChars)
        {
            return $"exceeds {MaxNodeChars} characters in text or value.";
        }

        if (kind is not ("stack" or "row" or "grid" or "card" or "form" or "hidden") && string.IsNullOrWhiteSpace(node.Text))
        {
            return $"requires text for {kind}.";
        }

        if (node.Tone is not null && !ValidTone(kind, node.Tone))
        {
            return $"has an invalid tone for {kind}.";
        }

        if (kind is not ("form" or "button") && node.Action is not null)
        {
            return "has an action. Only forms and buttons can have actions.";
        }

        if (!field && kind is not ("button" or "tile" or "checkout") && node.Name is not null && (kind != "link" || !IsField(node.Name)))
        {
            return "has a name. Only fields and buttons can have names.";
        }

        if (node.Disabled && kind != "button")
        {
            return "uses disabled outside a button.";
        }

        if (node.Required && kind is not ("input" or "textarea" or "select"))
        {
            return "uses required outside an input or select.";
        }

        if (kind == "form")
        {
            if (form is not null)
            {
                return "cannot nest a form inside another form.";
            }

            if (!IsField(node.Action))
            {
                return "requires a valid form action. " + NameRule;
            }
        }

        if (field)
        {
            if (form is null)
            {
                return $"must be inside a form to submit the {kind} field.";
            }

            if (!IsField(node.Name))
            {
                return "requires a valid field name. " + NameRule;
            }

            if (form.Buttons.Contains(node.Name) || !form.Fields.Add(node.Name))
            {
                return "duplicates a field name in this form.";
            }
        }

        if (kind == "button")
        {
            if (form is null && !IsField(node.Action))
            {
                return "requires a valid button action outside a form. " + NameRule;
            }

            if (form is not null && !string.IsNullOrEmpty(node.Action) && node.Action != form.Action)
            {
                return "must omit its button action or match the form action.";
            }

            if (node.Name is null && node.Value is null)
            {
                return null;
            }

            if (!IsField(node.Name) || node.Value is null)
            {
                return "requires both a valid button name and a value. " + NameRule;
            }

            if (form?.Fields.Contains(node.Name) == true)
            {
                return "duplicates a field name in this form.";
            }

            form?.Buttons.Add(node.Name);
        }

        if (kind is "link" or "tile" or "audio" or "video" && !IsPageUrl(node.Value))
        {
            return "requires a local link starting with / and no fragment.";
        }

        if (kind == "checkout" && (form is not null || !IsField(node.Name) || node.Text?.Length > 120
            || node.Tone is not ("brl" or "usd" or "eur" or "gbp")
            || !int.TryParse(node.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount is < 1 or > 99999999))
        {
            return "requires a checkout reference, amount in minor units and supported currency outside a form.";
        }

        if (kind is "files" or "uploads" && !IsField(node.Value))
        {
            return "requires a valid file folder. " + NameRule;
        }

        if (kind == "tile" && (!IsField(node.Name) || node.Children is not [{ Kind: "text" }]))
        {
            return "requires an icon name and a short text description.";
        }

        if (kind == "nav" && (node.Children is not { Count: > 0 } ||
            node.Children.Any(child => child is not { Kind: "link" or "files" or "uploads" or "badge" })))
        {
            return "requires one or more links, folders or badges.";
        }

        if (kind == "progress" && (node.Value is null || node.Value.AsSpan().ContainsAnyExceptInRange('0', '9')
            || !int.TryParse(node.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var percent) || percent > 100))
        {
            return "requires an integer progress value from 0 to 100.";
        }

        if (kind is "metric" or "hidden" or "option" && node.Value is null)
        {
            return $"requires a value for {kind}.";
        }

        return null;
    }

    private static bool ValidTone(string kind, string tone)
    {
        if (kind == "checkout")
        {
            return tone is "brl" or "usd" or "eur" or "gbp";
        }

        if (kind == "input")
        {
            return tone is "text" or "email" or "number" or "date" or "time" or "month" or "tel" or "search";
        }

        return kind is not ("form" or "select" or "hidden" or "option" or "progress")
            && tone is "default" or "primary" or "muted" or "success" or "warning" or "danger";
    }

    private sealed class Form(string action)
    {
        public string Action { get; } = action;
        public HashSet<string> Fields { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Buttons { get; } = new(StringComparer.Ordinal);
    }
}
