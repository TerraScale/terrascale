using System.Globalization;

namespace TerraScale.Apps;

public sealed class Node
{
    internal Node(
        string kind,
        string? text = null,
        string? value = null,
        string? action = null,
        string? name = null,
        string? tone = null,
        bool disabled = false,
        bool required = false,
        Node[]? children = null)
    {
        Kind = kind;
        Text = text;
        Value = value;
        Action = action;
        Name = name;
        Tone = tone;
        Disabled = disabled;
        Required = required;
        Children = children is null ? null : [.. children];
    }

    internal string Kind { get; }
    internal string? Text { get; }
    internal string? Value { get; }
    internal string? Action { get; }
    internal string? Name { get; }
    internal string? Tone { get; }
    internal bool Disabled { get; }
    internal bool Required { get; }
    internal Node[]? Children { get; }
}

public sealed partial class Response
{
    internal Response()
    {
    }

    internal int Status { get; set; } = 200;
    internal string? Partition { get; init; }
    internal string? Body { get; init; }
    internal string? Format { get; init; }
    internal string? Title { get; init; }
    internal string? Description { get; set; }
    internal string? Brand { get; set; }
    internal string? Accent { get; set; }
    internal string? Language { get; set; }
    internal bool Live { get; set; } = true;
    internal Node[]? Children { get; init; }

    public Response WithBrand(string brand, string accent = "blue", string language = "en")
    {
        Brand = brand;
        Accent = accent;
        Language = language;
        return this;
    }

    public Response WithDescription(string description)
    {
        Description = description;
        return this;
    }

    public Response WithoutLive()
    {
        Live = false;
        return this;
    }

    public Response WithStatus(int status)
    {
        Status = status;
        return this;
    }

    public static Response Text(string text, int status = 200) => new() { Body = text, Format = "text", Status = status };

    public static Response AcceptPayment() => Text("accepted");

    public static Response Json(string json, int status = 200) => new() { Body = json, Format = "json", Status = status };

    public static Response OpenPartition(string name) => new() { Partition = name };
}

public static class UI
{
    public static Response Page(string title, params Node[] children) => new() { Title = title, Children = [.. children] };

    public static Node Stack(params Node[] children) => new("stack", children: children);

    public static Node Row(params Node[] children) => new("row", children: children);

    public static Node Grid(params Node[] children) => new("grid", children: children);

    public static Node Card(string title, params Node[] children) => new("card", title, children: children);

    public static Node Sidebar(string title, params Node[] sections) => new("sidebar", title, children: sections);

    public static Node Navigation(string title, params Node[] links) => new("nav", title, children: links);

    public static Node Details(string title, params Node[] children) => new("details", title, children: children);

    public static Node Tile(string title, string description, string path, string icon = "layers", string? tone = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        return new("tile", title, path, name: icon, tone: tone, children: [Text(description)]);
    }

    public static Node Heading(string text) => new("heading", text);

    public static Node Text(string text, string? tone = null) => new("text", text, tone: tone);

    public static Node Badge(string text, string? tone = null) => new("badge", text, tone: tone);

    public static Node Notice(string text, string? tone = null) => new("notice", text, tone: tone);

    public static Node Metric(string label, string value, string? tone = null) => new("metric", label, value, tone: tone);

    public static Node Progress(string label, int percent) => new("progress", label, percent.ToString(CultureInfo.InvariantCulture));

    public static Node Link(string text, string path, string? tone = null, string? icon = null) => new("link", text, path, name: icon, tone: tone);

    public static Node Account(Request request, string page = "/", string language = "en")
    {
        var guest = request.UserId == "";
        var label = language == "pt-BR" ? guest ? "Entrar" : "Sair" : guest ? "Sign in" : "Sign out";
        var target = guest ? "login" : "logout";
        var suffix = language == "pt-BR" ? "&lang=pt-BR" : "";
        return Link(label, $"/_auth/{target}?page={Uri.EscapeDataString(guest ? page : "/")}{suffix}", guest ? "primary" : null);
    }

    public static Node Checkout(string label, string reference, int amount, string currency = "brl") =>
        new("checkout", label, amount.ToString(CultureInfo.InvariantCulture), name: reference, tone: currency);

    public static Node Uploads(string text, string folder) => new("uploads", text, folder);

    public static Node Audio(string label, string path) => new("audio", label, path);

    public static Node Video(string label, string path) => new("video", label, path);

    public static Node Files(string text, string folder = "private") => new("files", text, folder);

    public static Node Button(
        string text,
        string? action = null,
        string? name = null,
        string? value = null,
        bool disabled = false,
        string? tone = null) =>
        new("button", text, value, action: action, name: name, tone: tone, disabled: disabled);

    public static Node Form(string action, params Node[] children) => new("form", action: action, children: children);

    public static Node Input(string name, string label, string value = "", string type = "text", bool required = false) =>
        new("input", label, value, name: name, tone: type, required: required);

    public static Node TextArea(string name, string label, string value = "", bool required = false) =>
        new("textarea", label, value, name: name, required: required);

    public static Node Hidden(string name, string value) => new("hidden", value: value, name: name);

    public static Node Select(string name, string label, string value, params Node[] options) =>
        new("select", label, value, name: name, children: options);

    public static Node Option(string text, string value) => new("option", text, value);
}
