namespace TerraScale.Ui.Runtime;

public sealed record HostedAuthRoutes(string Submit, string Switch, string Home)
{
    public string? Next { get; init; }

    public string? ForgotPassword { get; init; }

    public string? EmailCode { get; init; }

    public string? MagicLink { get; init; }

    public string? Google { get; init; }

    public string? GitHub { get; init; }

    public string? PasskeyScript { get; init; }

    public static HostedAuthRoutes Preview { get; } = new("#", "#", "#")
    {
        ForgotPassword = "#",
        EmailCode = "#",
        MagicLink = "#",
        Google = "#",
        GitHub = "#",
    };
}
