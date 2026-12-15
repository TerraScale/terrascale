namespace TerraScale.Ui.Runtime;

public sealed record PlatformLogin(AuthBranding Branding, AuthMethods Methods)
{
    public static PlatformLogin Default { get; } = new(AuthBranding.Platform, AuthMethods.Platform);
}

public sealed class PlatformLoginPage(IHttpClientFactory httpClientFactory, DashboardOptions options, TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private PlatformLogin? _cached;
    private long _expiresAt;
    private long _generation;

    public void Invalidate()
    {
        lock (_gate)
        {
            _generation++;
            _cached = null;
            _expiresAt = 0;
        }
    }

    public async ValueTask<PlatformLogin> GetAsync(CancellationToken cancellationToken)
    {
        long generation;
        lock (_gate)
        {
            if (_cached is { } cached && _timeProvider.GetTimestamp() < _expiresAt)
            {
                return cached;
            }

            generation = _generation;
        }

        using var client = new TerraScaleClient(new TerraScaleClientOptions
        {
            BaseUrl = options.ApiBaseUri,
            HttpClient = httpClientFactory.CreateClient(DashboardSdkFactory.HttpClientName),
            Timeout = LookupTimeout,
            MaxAttempts = 1,
            DefaultHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [DashboardOptions.ConsoleHeader] = options.ConsoleSecret,
            },
        });
        var outcome = await client.Auth.LoginPage(options.PlatformProjectId).GetAsync(cancellationToken);
        if (outcome is LoginPageSettings settings)
        {
            var resolved = new PlatformLogin(ToBranding(settings.Branding), ToMethods(settings.Methods));
            lock (_gate)
            {
                if (_generation == generation)
                {
                    _cached = resolved;
                    _expiresAt = _timeProvider.GetTimestamp() + (long)(CacheLifetime.TotalSeconds * _timeProvider.TimestampFrequency);
                }
            }

            return resolved;
        }

        return PlatformLogin.Default;
    }

    public static AuthBranding ToBranding(LoginPageBranding branding)
    {
        ArgumentNullException.ThrowIfNull(branding);
        return new AuthBranding(
            branding.BrandName,
            branding.LogoUrl,
            branding.Accent,
            branding.Theme,
            branding.Layout,
            branding.Heading,
            branding.Subtitle,
            branding.AsideTitle,
            branding.AsideBody,
            branding.TermsUrl,
            branding.PrivacyUrl).Normalized();
    }

    public static AuthMethods ToMethods(LoginPageMethods methods)
    {
        ArgumentNullException.ThrowIfNull(methods);
        return new AuthMethods(methods.Password, methods.EmailCode, methods.MagicLink, methods.Passkey, methods.Google, methods.GitHub);
    }

    public static LoginPageBranding FromBranding(AuthBranding branding)
    {
        ArgumentNullException.ThrowIfNull(branding);
        return new LoginPageBranding(
            branding.BrandName,
            branding.LogoUrl,
            branding.Accent,
            branding.Theme,
            branding.Layout,
            branding.Heading,
            branding.Subtitle,
            branding.AsideTitle,
            branding.AsideBody,
            branding.TermsUrl,
            branding.PrivacyUrl);
    }

    public static LoginPageMethods FromMethods(AuthMethods methods)
    {
        ArgumentNullException.ThrowIfNull(methods);
        return new LoginPageMethods(methods.Password, methods.EmailCode, methods.MagicLink, methods.Passkey, methods.Google, methods.GitHub);
    }
}
