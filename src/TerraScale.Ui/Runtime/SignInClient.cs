namespace TerraScale.Ui.Runtime;

public sealed record SignInClient(string Browser, string System, string? Country)
{
    public const string Header = "X-TerraScale-Sign-In-Client";
    public const string Other = "Other";
    public const string Cli = "CLI";
    public const int MaxDeviceNameLength = 64;

    private const string UserAgentHeader = "User-Agent";
    private const string CountryHeader = "CF-IPCountry";
    private const string UnknownCountry = "XX";
    private const char Separator = '|';

    private static readonly (string Token, string Name)[] Browsers =
    [
        ("Edg", "Edge"),
        ("OPR/", "Opera"),
        ("OPiOS/", "Opera"),
        ("SamsungBrowser/", "Samsung Internet"),
        ("Vivaldi/", "Vivaldi"),
        ("Firefox/", "Firefox"),
        ("FxiOS/", "Firefox"),
        ("CriOS/", "Chrome"),
        ("Chrome/", "Chrome"),
        ("Safari/", "Safari"),
    ];

    private static readonly (string Token, string Name)[] Systems =
    [
        ("Windows NT", "Windows"),
        ("iPhone", "iOS"),
        ("iPad", "iPadOS"),
        ("Android", "Android"),
        ("CrOS", "ChromeOS"),
        ("Macintosh", "macOS"),
        ("Linux", "Linux"),
    ];

    public static SignInClient FromBrowser(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var headers = context.Request.Headers;
        var agent = headers[UserAgentHeader].ToString();
        return new SignInClient(Match(agent, Browsers), Match(agent, Systems), KnownCountry(headers[CountryHeader].ToString()));
    }

    public static SignInClient? Decode(string? text) =>
        text?.Split(Separator) is [var browser, var system, var country]
            ? new SignInClient(KnownName(browser, Browsers), KnownName(system, Systems), KnownCountry(country))
            : null;

    public static SignInClient? DecodeStored(string? text) =>
        text?.Split(Separator) is [Cli, var device, var country] && IsDeviceName(device)
            ? new SignInClient(Cli, device, KnownCountry(country))
            : Decode(text);

    public static bool IsDeviceName(string? name) =>
        name is { Length: > 0 and <= MaxDeviceNameLength } && !name.Contains(Separator) && !name.Any(char.IsControl);

    public string Encode() => string.Join(Separator, Browser, System, Country);

    private static string Match(string agent, (string Token, string Name)[] known) =>
        known.FirstOrDefault(entry => agent.Contains(entry.Token, StringComparison.Ordinal)).Name ?? Other;

    private static string KnownName(string name, (string Token, string Name)[] known) =>
        known.Any(entry => string.Equals(entry.Name, name, StringComparison.Ordinal)) ? name : Other;

    private static string? KnownCountry(string code) =>
        code is [>= 'A' and <= 'Z', >= 'A' and <= 'Z'] && code != UnknownCountry ? code : null;
}
