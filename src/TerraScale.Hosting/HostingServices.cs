using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TerraScale.Hosting;

public static class HostingServices
{
    private const int PreflightMaxTimeoutMs = 5_000;

    public static IServiceCollection AddApplicationHosting(
        this IServiceCollection services, HostingDatabase database, AppOrigins origins)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(database);
        services.AddSingleton(origins);
        services.AddSingleton<HostingSchema>();
        services.AddSingleton<AppCatalog>();
        services.AddSingleton<AppBundles>();
        services.AddSingleton<PasswordHasher>();
        services.AddSingleton<AppIdentity>();
        services.TryAddSingleton(new AppAuthSecret(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        services.AddSingleton<AppAuthKeys>();
        services.AddSingleton<AppAuthClients>();
        services.AddSingleton<AppAuthGrants>();
        services.AddSingleton<AppAuthLogouts>();
        services.TryAddSingleton(new AppAuthLimits());
        services.TryAddSingleton<AppAuthLogoutSignal>();
        services.AddSingleton<AppAuth>();
        services.AddSingleton<AppQuota>();
        services.AddSingleton<AppService>();
        services.TryAddSingleton(AppMerchantDirectory.Disabled);
        services.TryAddSingleton<InvokeAppPayment>(static _ => static (_, _, _, _, _) => ValueTask.FromResult<AppCallResult>(HostingError.Failed()));
        services.AddSingleton<PaymentStore>();
        services.AddSingleton<AppPayments>();
        services.AddSingleton<AppWeb>();

        services.TryAddSingleton(static sp => new AppLogStream(sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<LogModule>();
        services.AddSingleton<IAppHostModule>(static sp => sp.GetRequiredService<LogModule>());
        services.TryAddSingleton<AppFaultLog>(static sp =>
        {
            var logs = sp.GetRequiredService<AppLogStream>();
            return (invocation, exportName, fault, message) => RecordExecutorFault(logs, invocation, exportName, fault, message);
        });
        services.TryAddSingleton<AppReleaseStore>();
        services.TryAddSingleton<AppReleaseCache>();
        services.TryAddSingleton(static sp => new AppInstanceManager(
            time: sp.GetRequiredService<TimeProvider>(),
            releases: sp.GetRequiredService<AppReleaseCache>()));
        services.TryAddSingleton(static sp => new AppModuleCache(
            sp.GetRequiredService<IAppBlobs>(),
            sp.GetRequiredService<AppModuleCompile>(),
            instances: sp.GetRequiredService<AppInstanceManager>()));
        services.TryAddSingleton(static sp => new AppWasmThreads(sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(static sp => new AppExecutor(
            sp.GetRequiredService<AppModuleCache>(),
            sp.GetRequiredService<AppWasmThreads>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<AppFaultLog>()));
        services.TryAddSingleton<AppModuleWarm>(static sp => sp.GetRequiredService<AppModuleCache>().WarmAsync);
        services.TryAddSingleton<AppPreflight>(static sp =>
        {
            var executor = sp.GetRequiredService<AppExecutor>();
            var resolvedOrigins = sp.GetRequiredService<AppOrigins>();
            var time = sp.GetRequiredService<TimeProvider>();
            return (source, ct) => RunPreflightAsync(executor, resolvedOrigins, time, source, ct);
        });
        services.TryAddSingleton<AppReleaseService>();
        return services;
    }

    private static void RecordExecutorFault(
        AppLogStream logs,
        AppInvocation invocation,
        string exportName,
        GuestFault fault,
        string message)
    {
        var (code, status) = fault switch
        {
            GuestFault.Fuel => ("app_timeout", 504),
            GuestFault.Memory => ("app_memory_limit", 502),
            GuestFault.Cancelled => ("app_timeout", 504),
            GuestFault.MissingExport => ("app_missing_export", 502),
            GuestFault.Trap => ("app_trap", 502),
            GuestFault.Reported => ("app_error", 502),
            GuestFault.Malformed => ("app_malformed", 502),
            _ => ("app_failed", 502),
        };
        logs.RecordFault(invocation.Key, invocation.Trigger, invocation.Version, code, status, path: exportName, tenantId: invocation.Tenant?.Id);
        if (!string.IsNullOrWhiteSpace(message))
        {
            var fields = new Dictionary<string, string>(2, StringComparer.Ordinal)
            {
                ["export"] = exportName,
                ["fault"] = code,
            };
            logs.RecordGuestLine(invocation.Key, AppLogLevel.Error, message, fields, invocation.Id, invocation.Version, invocation.Tenant?.Id);
        }
    }

    private static async ValueTask<HostingResult> RunPreflightAsync(
        AppExecutor executor,
        AppOrigins origins,
        TimeProvider time,
        AppModuleSource source,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var timeoutMs = Math.Clamp(source.Manifest.Limits.TimeoutMs, 1, PreflightMaxTimeoutMs);
        var invocation = new AppInvocation(
            source.Key,
            source.Version,
            source.Manifest,
            AppTrigger.Preflight,
            user: null,
            tenant: null,
            deadline: now + TimeSpan.FromMilliseconds(timeoutMs));
        var url = origins.Url(source.Key);
        var parsed = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;
        var host = parsed?.Host ?? $"{source.Key.Name}.localhost";
        var scheme = parsed?.Scheme ?? "https";
        var meta = JsonSerializer.SerializeToElement(
            new PreflightRequestMeta(
                invocation.Id,
                "GET",
                "/",
                string.Empty,
                [],
                EmptyMap,
                host,
                scheme,
                string.Empty,
                "127.0.0.1",
                source.Key.Name,
                source.Version,
                null,
                null,
                [],
                EmptyMap,
                now.ToString("O", CultureInfo.InvariantCulture)),
            HostingJson.Options);
        var result = await executor.InvokeAsync(invocation, source, new AppCall("handle", meta), cancellationToken).ConfigureAwait(false);
        return result switch
        {
            AppCallOutput output => ValidatePreflightOutput(output),
            HostingError { Code: "app_missing_export" } => HostingError.Invalid("The application module must export 'handle'."),
            HostingError { Status: >= 500 } error => HostingError.Invalid($"The application failed preflight on GET /: {error.Message}"),
            HostingError error => error,
        };
    }

    private static HostingResult ValidatePreflightOutput(AppCallOutput output)
    {
        if (output.Meta.ValueKind != JsonValueKind.Object
            || !output.Meta.TryGetProperty("status", out var statusElement)
            || statusElement.ValueKind != JsonValueKind.Number
            || !statusElement.TryGetInt32(out var status)
            || status is < 100 or > 599)
        {
            return HostingError.Invalid("The application returned an invalid HTTP response metadata frame during preflight.");
        }

        return status >= 500
            ? HostingError.Invalid($"The application returned status {status.ToString(CultureInfo.InvariantCulture)} during preflight on GET /.")
            : new HostingSuccess();
    }

    private static readonly Dictionary<string, string> EmptyMap = new(StringComparer.Ordinal);

    private sealed record PreflightRequestMeta(
        string Id,
        string Method,
        string Path,
        string Query,
        string[][] Headers,
        Dictionary<string, string> Cookies,
        string Host,
        string Scheme,
        string Mount,
        string Ip,
        string App,
        string Version,
        object? Tenant,
        object? User,
        object[] Uploads,
        Dictionary<string, string> Fields,
        string Time);
}
