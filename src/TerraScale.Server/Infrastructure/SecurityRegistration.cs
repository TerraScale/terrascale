using System.Globalization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed record SecurityConfig(int AuthRateLimitPerMinute, long MaxObjectBytes)
{
    public const int DefaultAuthRateLimitPerMinute = 60;
    public const long DefaultMaxObjectBytes = 104_857_600L;

    public static SecurityConfig FromEnvironment() =>
        new(
            ReadPositiveInt("TS_AUTH_RATE_LIMIT_PER_MINUTE", DefaultAuthRateLimitPerMinute),
            ReadPositiveLong("TS_MAX_OBJECT_BYTES", DefaultMaxObjectBytes));

    private static int ReadPositiveInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;

    private static long ReadPositiveLong(string name, long fallback) =>
        long.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : fallback;
}

public static class SecurityRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTerraScaleSecurity()
        {
            services.TryAddSingleton(SecurityConfig.FromEnvironment());
            services.AddSingleton<LocalRateLimiter>();
            services.AddSingleton<CookieCsrfMiddleware>();
            services.AddSingleton<OAuthConsentTokens>();
            return services;
        }
    }

    extension(WebApplication app)
    {
        public WebApplication UseTerraScaleSecurity()
        {
            var limiter = app.Services.GetRequiredService<LocalRateLimiter>();
            var csrf = app.Services.GetRequiredService<CookieCsrfMiddleware>();
            app.Use((context, next) => limiter.InvokeAsync(context, next));
            app.Use((context, next) => csrf.InvokeAsync(context, next));
            return app;
        }
    }
}
