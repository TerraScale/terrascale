namespace TerraScale.Server.Features.Auth;

public sealed record AuthHardeningConfig(bool RevokeFamilyOnCodeReplay)
{
    public static AuthHardeningConfig FromEnvironment() =>
        new(!string.Equals(
            Environment.GetEnvironmentVariable("TS_OAUTH_CODE_REPLAY_REVOKES_TOKENS")?.Trim(),
            "false",
            StringComparison.OrdinalIgnoreCase));
}
