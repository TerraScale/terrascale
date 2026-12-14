namespace TerraScale.Sdk;

public sealed partial class AuthClient
{
    public LoginPageClient LoginPage(string projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        return new LoginPageClient(_transport, projectId);
    }
}

public sealed record LoginPageBranding(
    string BrandName,
    string LogoUrl,
    string Accent,
    string Theme,
    string Layout,
    string Heading,
    string Subtitle,
    string AsideTitle,
    string AsideBody,
    string TermsUrl,
    string PrivacyUrl);

public sealed record LoginPageMethods(bool Password, bool EmailCode, bool MagicLink, bool Passkey, bool Google, bool GitHub);

public sealed record LoginPageSettings(
    string ProjectId,
    bool Customized,
    LoginPageBranding Branding,
    LoginPageMethods Methods,
    IReadOnlyList<string> AvailableMethods,
    DateTimeOffset? UpdatedAt);

internal sealed record UpdateLoginPageRequest(LoginPageBranding Branding, LoginPageMethods Methods);

public readonly union LoginPageOutcome(LoginPageSettings, ApiFailure) : ISdkOutcome<LoginPageOutcome>
{
    static LoginPageOutcome ISdkOutcome<LoginPageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed class LoginPageClient
{
    private readonly SdkTransport _transport;
    private readonly string _path;

    internal LoginPageClient(SdkTransport transport, string projectId)
    {
        _transport = transport;
        ProjectId = projectId;
        _path = $"{ProjectsClient.ProjectPath(projectId)}/auth/page";
    }

    public string ProjectId { get; }

    public Task<LoginPageOutcome> GetAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<LoginPageSettings, LoginPageOutcome>(
            _path, SdkWireJsonContext.Default.LoginPageSettings, static body => body, cancellationToken);

    public Task<LoginPageOutcome> UpdateAsync(LoginPageBranding branding, LoginPageMethods methods, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(branding);
        ArgumentNullException.ThrowIfNull(methods);
        return _transport.SendBodyAsync<UpdateLoginPageRequest, LoginPageSettings, LoginPageOutcome>(
            HttpMethod.Put,
            _path,
            new UpdateLoginPageRequest(branding, methods),
            SdkWireJsonContext.Default.UpdateLoginPageRequest,
            SdkWireJsonContext.Default.LoginPageSettings,
            static body => body,
            cancellationToken);
    }

    public Task<LoginPageOutcome> ResetAsync(CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<LoginPageSettings, LoginPageOutcome>(
            _path, SdkWireJsonContext.Default.LoginPageSettings, static body => body, cancellationToken);
}
