using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting;

internal sealed partial class CloudflareCustomHostnames(
    CustomHostnameSettings? settings,
    IHttpClientFactory httpClientFactory,
    CertificateChecks checks,
    TimeProvider timeProvider,
    ILogger<CloudflareCustomHostnames> logger)
{
    public const string HttpClientName = "TerraScale.Cloudflare.CustomHostnames";
    public const string ConfigVariable = "TS_APP_CUSTOM_HOSTNAMES_FILE";
    public const string ClaimMetadataKey = "terrascale_claim";

    private const int MaxResponseBytes = 256 * 1024;
    private const int DuplicateHostnameCode = 1406;
    private const int HostnameNotFoundCode = 1436;
    private const int NoQuotaCode = 1404;
    private const int QuotaExceededCode = 1405;
    private const int NoMetadataAccessCode = 1413;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PendingRecheck = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RecordsRecheck = TimeSpan.FromSeconds(5);
    private static readonly SearchValues<char> TokenChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.~+/=");
    private static readonly SearchValues<char> IdChars = SearchValues.Create("0123456789abcdefABCDEF-");

    private static readonly CustomHostnameManual Manual =
        new("Custom hostname TLS provisioning is not configured. Connect custom domains manually.");

    private static readonly CustomHostnameUnavailable Unavailable =
        new("The certificate provider is unavailable. Retry with the same claim.", null);

    public bool IsEnabled => settings is not null;

    public static CustomHostnameSettings? LoadSettings(ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var path = Environment.GetEnvironmentVariable(ConfigVariable);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InvalidOperationException($"Use an absolute path for {ConfigVariable}.");
        }

        using var document = JsonDocument.Parse(System.IO.File.ReadAllBytes(path));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"Use a JSON object in {ConfigVariable}.");
        }

        var zoneId = Text(root, "zoneId");
        var zoneName = NormalizeHost(Text(root, "zoneName"));
        var target = NormalizeHost(Text(root, "target"));
        var tokenFile = Text(root, "tokenFile");
        var minTls = Text(root, "minTlsVersion") ?? "1.2";
        var apiBase = Text(root, "apiBaseUrl") ?? "https://api.cloudflare.com/client/v4";
        var checkSeconds = !root.TryGetProperty("secondsBetweenChecks", out var pause) ? CertificateCheck.MaxSeconds
            : pause.ValueKind == JsonValueKind.Number && pause.TryGetInt32(out var seconds) ? seconds : 0;
        var claimMetadata = !root.TryGetProperty("claimMetadata", out var claim) || claim.ValueKind != JsonValueKind.False;

        if (zoneId is not { Length: 32 } || zoneId.AsSpan().ContainsAnyExcept(IdChars) || zoneId.Contains('-', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Use the 32 character Cloudflare zone identifier in zoneId.");
        }
        if (zoneName is null || !IsHostname(zoneName) || target is null || !IsHostname(target) || !IsWithin(target, zoneName))
        {
            throw new InvalidOperationException("Use a valid zoneName and a target hostname inside that zone.");
        }
        if (minTls is not ("1.2" or "1.3"))
        {
            throw new InvalidOperationException("Use 1.2 or 1.3 for minTlsVersion.");
        }
        if (checkSeconds is < 1 or > CertificateCheck.MaxSeconds)
        {
            throw new InvalidOperationException("Use 1 to 60 for secondsBetweenChecks.");
        }
        if (!Uri.TryCreate(apiBase.TrimEnd('/'), UriKind.Absolute, out var apiUri)
            || !(apiUri.Scheme == Uri.UriSchemeHttps || apiUri.IsLoopback && config.IsLocalDev)
            || !string.IsNullOrEmpty(apiUri.Query) || !string.IsNullOrEmpty(apiUri.Fragment))
        {
            throw new InvalidOperationException("Use an HTTPS Cloudflare API base URL in apiBaseUrl.");
        }
        if (tokenFile is null || !Path.IsPathFullyQualified(tokenFile))
        {
            throw new InvalidOperationException("Use an absolute path for tokenFile.");
        }

        var token = System.IO.File.ReadAllText(tokenFile).Trim();
        if (token.Length is < 20 or > 512 || token.AsSpan().ContainsAnyExcept(TokenChars))
        {
            throw new InvalidOperationException("Invalid Cloudflare API token in tokenFile.");
        }

        var reserved = new List<string> { zoneName };
        if (Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var publicUri) && NormalizeHost(publicUri.Host) is { } publicHost)
        {
            reserved.Add(publicHost);
        }
        if (NormalizeHost(Environment.GetEnvironmentVariable("TS_APPS_DOMAIN")) is { } appsDomain)
        {
            reserved.Add(appsDomain);
        }

        return new CustomHostnameSettings(zoneId.ToLowerInvariant(), zoneName, target, token,
            new Uri(apiUri.AbsoluteUri.TrimEnd('/') + "/"), claimMetadata, minTls, checkSeconds, reserved);
    }

    public async ValueTask<CustomHostnameOutcome> ProvisionAsync(CustomHostnameClaim claim, CancellationToken ct)
    {
        if (settings is null)
        {
            return Manual;
        }
        if (Validate(settings, claim) is { } invalid)
        {
            return invalid;
        }

        var hostname = NormalizeHost(claim.Domain.Hostname)!;
        switch (await FindAsync(settings, hostname, ct))
        {
            case FoundHostname found:
                return await CheckAgainAsync(settings, claim, found.Record, ct);
            case ProviderFailure failure:
                return failure.Outcome;
        }

        await checks.TryStartAsync(new CertificateCheck(hostname, settings.SecondsBetweenChecks), ct);
        var created = await SendAsync(settings, HttpMethod.Post, "custom_hostnames", CreateBody(settings, claim, hostname), ct);
        if (created.Record is { } record && created.Success)
        {
            LogCreated(logger, record.Id);
            return Owned(settings, claim, record);
        }
        if (created.Codes.Contains(DuplicateHostnameCode) || created.Uncertain)
        {
            return await FindAsync(settings, hostname, ct) switch
            {
                FoundHostname found => Owned(settings, claim, found.Record),
                NoHostname when created.Uncertain => Unavailable,
                NoHostname => new CustomHostnameConflict("The certificate provider reported this hostname as taken. It was not adopted."),
                ProviderFailure failure => failure.Outcome,
            };
        }
        return Failure(created);
    }

    private async ValueTask<CustomHostnameOutcome> CheckAgainAsync(
        CustomHostnameSettings settings, CustomHostnameClaim claim, HostnameRecord record, CancellationToken ct)
    {
        var current = Owned(settings, claim, record);
        if (current is not CustomHostnameStatus status || !CanCheckAgain(status)
            || !await checks.TryStartAsync(new CertificateCheck(record.Hostname, settings.SecondsBetweenChecks), ct))
        {
            return current;
        }

        var patched = await SendAsync(settings, HttpMethod.Patch, "custom_hostnames/" + Uri.EscapeDataString(record.Id),
            CheckAgainBody(settings, record), ct);
        if (patched.Record is { } updated && patched.Success)
        {
            LogCheckedAgain(logger, record.Id, status.HostnameState, status.CertificateState);
            return Owned(settings, claim, updated);
        }
        if (patched.Codes.Contains(HostnameNotFoundCode) || patched.Status == HttpStatusCode.NotFound)
        {
            return new CustomHostnameMissing(record.Id);
        }
        return status.Phase == CustomHostnamePhase.Pending ? current : Failure(patched);
    }

    private static bool CanCheckAgain(CustomHostnameStatus status) => status.Phase switch
    {
        CustomHostnamePhase.Stalled => true,
        CustomHostnamePhase.Pending => status.CertificateState == "pending_validation"
            || status is { HostnameState: "pending", CertificateState: "active" },
        _ => false,
    };

    public async ValueTask<CustomHostnameRemoval> RemoveAsync(CustomHostnameClaim claim, string? providerId, CancellationToken ct)
    {
        if (settings is null)
        {
            return Manual;
        }
        if ((Validate(settings, claim) ?? (providerId is null ? null : ValidateId(providerId))) is { } invalid)
        {
            return invalid;
        }

        var hostname = NormalizeHost(claim.Domain.Hostname)!;
        var lookup = providerId is null
            ? await FindAsync(settings, hostname, ct)
            : await GetAsync(settings, providerId, ct);
        HostnameRecord record;
        switch (lookup)
        {
            case NoHostname:
                return new CustomHostnameRemoved(providerId);
            case ProviderFailure failure:
                return failure.Outcome switch
                {
                    CustomHostnameRejected rejected => rejected,
                    CustomHostnameUnavailable unavailable => unavailable,
                    _ => Unavailable,
                };
            case FoundHostname found:
                record = found.Record;
                break;
            default:
                return Unavailable;
        }
        if (Ownership(settings, claim, record) is { } conflict)
        {
            return conflict;
        }

        var deleted = await SendAsync(settings, HttpMethod.Delete, "custom_hostnames/" + Uri.EscapeDataString(record.Id), null, ct);
        if (deleted.Success || deleted.Status == HttpStatusCode.NotFound || deleted.Codes.Contains(HostnameNotFoundCode))
        {
            LogRemoved(logger, record.Id);
            return new CustomHostnameRemoved(record.Id);
        }
        return Failure(deleted) switch
        {
            CustomHostnameRejected rejected => rejected,
            CustomHostnameUnavailable unavailable => unavailable,
            _ => Unavailable,
        };
    }

    private static CustomHostnameRejected? Validate(CustomHostnameSettings settings, CustomHostnameClaim? claim)
    {
        if (claim?.Domain is not { } domain || domain.ProjectId is not { Length: 26 }
            || string.IsNullOrWhiteSpace(domain.VerificationId) || domain.VerifiedAt == default
            || !AppOrigins.IsValidName(claim.App) || claim.ClaimId is not { Length: >= 16 and <= 64 }
            || claim.ClaimId.AsSpan().ContainsAnyExcept(TokenChars))
        {
            return new CustomHostnameRejected("ownership_unverified", "Verify project ownership of this domain first.");
        }

        var hostname = NormalizeHost(domain.Hostname);
        if (hostname is null || !IsHostname(hostname))
        {
            return new CustomHostnameRejected("invalid_hostname", "Use a fully qualified ASCII hostname without wildcards.");
        }
        foreach (var reserved in settings.ReservedDomains)
        {
            if (IsWithin(hostname, reserved) || IsWithin(reserved, hostname))
            {
                return new CustomHostnameRejected("reserved_hostname", "This hostname belongs to the platform.");
            }
        }
        return null;
    }

    private static CustomHostnameRejected? ValidateId(string? providerId) =>
        providerId is { Length: 36 } && !providerId.AsSpan().ContainsAnyExcept(IdChars)
            ? null
            : new CustomHostnameRejected("invalid_provider_id", "Unknown custom hostname reference.");

    private CustomHostnameOutcome Owned(CustomHostnameSettings settings, CustomHostnameClaim claim, HostnameRecord record) =>
        Ownership(settings, claim, record) is { } conflict ? conflict : ToStatus(settings, record);

    private CustomHostnameConflict? Ownership(CustomHostnameSettings settings, CustomHostnameClaim claim, HostnameRecord record)
    {
        if (!string.Equals(record.Hostname, NormalizeHost(claim.Domain.Hostname), StringComparison.Ordinal))
        {
            return new CustomHostnameConflict("The provider reference does not match this hostname.");
        }
        if (!settings.ClaimMetadata
            || !string.Equals(record.Claim, claim.ClaimId, StringComparison.Ordinal))
        {
            LogNotAdopted(logger, record.Id);
            return new CustomHostnameConflict("This hostname is already registered with the certificate provider outside this claim. It was not adopted.");
        }
        return null;
    }

    private static CustomHostnameStatus ToStatus(CustomHostnameSettings settings, HostnameRecord record)
    {
        var phase = Phase(record.Status, record.SslStatus);
        var records = new List<CustomHostnameDnsRecord>
        {
            new(CustomHostnameRecordPurpose.Routing, "CNAME", record.Hostname, settings.Target),
        };
        if (record.Status != "active" && record.OwnershipName is { } ownerName && record.OwnershipValue is { } ownerValue)
        {
            records.Add(new(CustomHostnameRecordPurpose.Ownership, "TXT", ownerName, ownerValue));
        }
        if (record.SslStatus != "active")
        {
            foreach (var (name, value) in record.CertificateRecords)
            {
                records.Add(new(CustomHostnameRecordPurpose.Certificate, "TXT", name, value));
            }
        }

        TimeSpan? recheck = phase switch
        {
            CustomHostnamePhase.Pending when record.SslStatus is "initializing" or "pending_validation"
                && record.CertificateRecords.Count == 0 => RecordsRecheck,
            CustomHostnamePhase.Pending => PendingRecheck,
            _ => null,
        };
        return new CustomHostnameStatus(record.Id, record.Hostname, phase, record.Status, record.SslStatus,
            records, record.Errors, recheck);
    }

    private static CustomHostnamePhase Phase(string status, string ssl) => (status, ssl) switch
    {
        ("active" or "active_redeploying", "active") => CustomHostnamePhase.Active,
        ("blocked" or "pending_blocked" or "test_blocked", _) => CustomHostnamePhase.Blocked,
        ("moved" or "deleted", _) => CustomHostnamePhase.Stalled,
        ("pending_deletion", _) or (_, "deleted" or "pending_deletion" or "deactivating" or "inactive") => CustomHostnamePhase.Deleted,
        ("test_failed", _) or (_, "validation_timed_out" or "issuance_timed_out" or "deployment_timed_out"
            or "initializing_timed_out" or "deletion_timed_out" or "expired") => CustomHostnamePhase.Stalled,
        _ => CustomHostnamePhase.Pending,
    };

    private async ValueTask<Lookup> FindAsync(CustomHostnameSettings settings, string requested, CancellationToken ct)
    {
        if (NormalizeHost(requested) is not { } hostname)
        {
            return new NoHostname();
        }
        var response = await SendAsync(settings, HttpMethod.Get,
            "custom_hostnames?hostname=" + Uri.EscapeDataString(hostname) + "&per_page=50", null, ct);
        if (!response.Success || response.List is not { } list)
        {
            return new ProviderFailure(Failure(response));
        }
        foreach (var item in list)
        {
            if (string.Equals(item.Hostname, hostname, StringComparison.Ordinal))
            {
                return new FoundHostname(item);
            }
        }
        return new NoHostname();
    }

    private async ValueTask<Lookup> GetAsync(CustomHostnameSettings settings, string providerId, CancellationToken ct)
    {
        var response = await SendAsync(settings, HttpMethod.Get, "custom_hostnames/" + Uri.EscapeDataString(providerId), null, ct);
        if (response.Success && response.Record is { } record
            && string.Equals(record.Id, providerId, StringComparison.OrdinalIgnoreCase))
        {
            return new FoundHostname(record);
        }
        if (response.Status == HttpStatusCode.NotFound || response.Codes.Contains(HostnameNotFoundCode))
        {
            return new NoHostname();
        }
        return new ProviderFailure(Failure(response));
    }

    private static CustomHostnameOutcome Failure(ApiResponse response)
    {
        if (response.Uncertain || response.Status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
            || (int)response.Status >= 500)
        {
            return new CustomHostnameUnavailable(Unavailable.Message, response.RetryAfter);
        }
        if (response.Codes.Contains(NoQuotaCode) || response.Codes.Contains(QuotaExceededCode))
        {
            return new CustomHostnameRejected("custom_hostname_quota", "The custom hostname allowance is used up. Contact support.");
        }
        if (response.Codes.Contains(NoMetadataAccessCode))
        {
            return new CustomHostnameRejected("provider_misconfigured", "Custom hostname provisioning is misconfigured. Contact support.");
        }
        if (response.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new CustomHostnameRejected("provider_misconfigured", "Custom hostname provisioning is misconfigured. Contact support.");
        }
        if (response.Codes.Contains(DuplicateHostnameCode) || response.Status == HttpStatusCode.Conflict)
        {
            return new CustomHostnameConflict("The certificate provider rejected a conflicting change.");
        }
        return new CustomHostnameRejected("invalid_hostname", "The certificate provider rejected this hostname.");
    }

    private async ValueTask<ApiResponse> SendAsync(
        CustomHostnameSettings settings, HttpMethod method, string relative, byte[]? body, CancellationToken ct)
    {
        var uri = new Uri(settings.ApiBase, "zones/" + Uri.EscapeDataString(settings.ZoneId) + "/" + relative);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            request.Content = content;
        }

        using var timeout = new CancellationTokenSource(RequestTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var client = httpClientFactory.CreateClient(HttpClientName);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var bytes = await ReadAsync(response, linked.Token);
            var hint = response.Headers.RetryAfter;
            var retryAfter = hint?.Delta ?? (hint?.Date - timeProvider.GetUtcNow());
            var parsed = Parse(response.StatusCode, bytes, retryAfter);
            if (!parsed.Success)
            {
                LogProviderStatus(logger, method.Method, (int)response.StatusCode,
                    string.Join(',', parsed.Codes.Select(static code => code.ToString(CultureInfo.InvariantCulture))));
            }
            return parsed;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LogProviderTimedOut(logger, method.Method);
            return ApiResponse.Unknown;
        }
        catch (HttpRequestException exception)
        {
            LogProviderFailed(logger, method.Method, exception.HttpRequestError.ToString());
            return ApiResponse.Unknown;
        }
    }

    private static async ValueTask<byte[]> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxResponseBytes];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0)
        {
            total += read;
        }
        return total == buffer.Length ? [] : buffer.AsSpan(0, total).ToArray();
    }

    private static ApiResponse Parse(HttpStatusCode status, byte[] body, TimeSpan? retryAfter)
    {
        var ok = (int)status is >= 200 and < 300;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ApiResponse(status, false, ok, [], null, null, retryAfter);
            }

            var success = root.TryGetProperty("success", out var flag) && flag.ValueKind == JsonValueKind.True;
            var codes = new List<int>();
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var error in errors.EnumerateArray())
                {
                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code)
                        && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var value))
                    {
                        codes.Add(value);
                    }
                }
            }

            HostnameRecord? record = null;
            List<HostnameRecord>? list = null;
            if (root.TryGetProperty("result", out var result))
            {
                if (result.ValueKind == JsonValueKind.Object)
                {
                    record = ReadRecord(result);
                }
                else if (result.ValueKind == JsonValueKind.Array)
                {
                    list = [];
                    foreach (var item in result.EnumerateArray())
                    {
                        if (ReadRecord(item) is { } entry)
                        {
                            list.Add(entry);
                        }
                    }
                }
            }

            var accepted = ok && success;
            return new ApiResponse(status, accepted, ok && !success && codes.Count == 0, codes, record, list, retryAfter);
        }
        catch (JsonException)
        {
            return new ApiResponse(status, false, ok, [], null, null, retryAfter);
        }
    }

    private static HostnameRecord? ReadRecord(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || Text(element, "id") is not { Length: 36 } id
            || id.AsSpan().ContainsAnyExcept(IdChars) || NormalizeHost(Text(element, "hostname")) is not { } hostname)
        {
            return null;
        }

        var ssl = element.TryGetProperty("ssl", out var sslElement) && sslElement.ValueKind == JsonValueKind.Object
            ? sslElement
            : default;
        var certificateRecords = new List<(string, string)>();
        var errors = new List<string>();
        if (ssl.ValueKind == JsonValueKind.Object)
        {
            if (ssl.TryGetProperty("validation_records", out var validation) && validation.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in validation.EnumerateArray())
                {
                    if (DnsName(Text(item, "txt_name")) is { } name && DnsValue(Text(item, "txt_value")) is { } value)
                    {
                        certificateRecords.Add((name, value));
                    }
                }
            }
            if (ssl.TryGetProperty("validation_errors", out var sslErrors) && sslErrors.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sslErrors.EnumerateArray())
                {
                    if (Message(Text(item, "message")) is { } message)
                    {
                        errors.Add(message);
                    }
                }
            }
        }
        if (element.TryGetProperty("verification_errors", out var verification) && verification.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in verification.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && Message(item.GetString()) is { } message)
                {
                    errors.Add(message);
                }
            }
        }

        string? ownerName = null;
        string? ownerValue = null;
        if (element.TryGetProperty("ownership_verification", out var owner) && owner.ValueKind == JsonValueKind.Object
            && string.Equals(Text(owner, "type"), "txt", StringComparison.OrdinalIgnoreCase))
        {
            ownerName = DnsName(Text(owner, "name"));
            ownerValue = DnsValue(Text(owner, "value"));
        }

        string? claim = null;
        if (element.TryGetProperty("custom_metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
        {
            claim = Text(metadata, ClaimMetadataKey);
        }

        return new HostnameRecord(
            id.ToLowerInvariant(),
            hostname,
            State(Text(element, "status")),
            State(ssl.ValueKind == JsonValueKind.Object ? Text(ssl, "status") : null),
            ownerName is null || ownerValue is null ? null : ownerName,
            ownerName is null || ownerValue is null ? null : ownerValue,
            certificateRecords,
            [.. errors.Take(8)],
            claim,
            ssl.ValueKind == JsonValueKind.Object ? ssl.Clone() : null);
    }

    private static byte[] CreateBody(CustomHostnameSettings settings, CustomHostnameClaim claim, string hostname)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("hostname", hostname);
            WriteSsl(writer, settings);
            if (settings.ClaimMetadata)
            {
                writer.WriteStartObject("custom_metadata");
                writer.WriteString(ClaimMetadataKey, claim.ClaimId);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] CheckAgainBody(CustomHostnameSettings settings, HostnameRecord record)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (record.Ssl is { } ssl && Text(ssl, "method") is not null && Text(ssl, "type") is not null)
            {
                writer.WriteStartObject("ssl");
                foreach (var property in ssl.EnumerateObject())
                {
                    if (property.Name is "method" or "type" or "settings" && property.Value.ValueKind != JsonValueKind.Null)
                    {
                        property.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            else
            {
                WriteSsl(writer, settings);
            }
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteSsl(Utf8JsonWriter writer, CustomHostnameSettings settings)
    {
        writer.WriteStartObject("ssl");
        writer.WriteString("method", "txt");
        writer.WriteString("type", "dv");
        writer.WriteStartObject("settings");
        writer.WriteString("min_tls_version", settings.MinTlsVersion);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string State(string? value) =>
        value is { Length: > 0 and <= 40 } && value.All(static c => char.IsAsciiLetterLower(c) || c == '_')
            ? value
            : "unknown";

    private static string? DnsName(string? value) =>
        NormalizeHost(value) is { Length: <= 253 } name && name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')
            ? name
            : null;

    private static string? DnsValue(string? value) =>
        value is { Length: > 0 and <= 255 } && value.All(static c => c is >= '!' and <= '~') ? value : null;

    private static string? Message(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var builder = new StringBuilder(Math.Min(value.Length, 300));
        foreach (var c in value)
        {
            if (builder.Length >= 300)
            {
                break;
            }
            builder.Append(char.IsControl(c) ? ' ' : c);
        }
        return builder.ToString().Trim();
    }

    private static string? NormalizeHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var host = value.Trim().ToLowerInvariant();
        return host.EndsWith('.') ? host[..^1] : host;
    }

    private static bool IsHostname(string host) =>
        host != "localhost" && host.Length <= 253 && host.Contains('.', StringComparison.Ordinal)
        && !host.Contains('*', StringComparison.Ordinal) && !IPAddress.TryParse(host, out _)
        && AppOrigins.IsValidDomain(host);

    private static bool IsWithin(string host, string domain) =>
        host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);

    private readonly union Lookup(FoundHostname, NoHostname, ProviderFailure);

    private sealed record FoundHostname(HostnameRecord Record);

    private sealed record NoHostname;

    private sealed record ProviderFailure(CustomHostnameOutcome Outcome);

    private sealed record HostnameRecord(
        string Id,
        string Hostname,
        string Status,
        string SslStatus,
        string? OwnershipName,
        string? OwnershipValue,
        IReadOnlyList<(string Name, string Value)> CertificateRecords,
        IReadOnlyList<string> Errors,
        string? Claim,
        JsonElement? Ssl);

    private sealed record ApiResponse(
        HttpStatusCode Status,
        bool Success,
        bool Uncertain,
        IReadOnlyList<int> Codes,
        HostnameRecord? Record,
        IReadOnlyList<HostnameRecord>? List,
        TimeSpan? RetryAfter)
    {
        public static readonly ApiResponse Unknown = new(0, false, true, [], null, null, null);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Custom hostname {ProviderId} created")]
    private static partial void LogCreated(ILogger logger, string providerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Custom hostname {ProviderId} is checked again (it was {HostnameState}, certificate {CertificateState})")]
    private static partial void LogCheckedAgain(ILogger logger, string providerId, string hostnameState, string certificateState);

    [LoggerMessage(Level = LogLevel.Information, Message = "Custom hostname {ProviderId} removed")]
    private static partial void LogRemoved(ILogger logger, string providerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Custom hostname {ProviderId} is registered outside this claim and was not adopted")]
    private static partial void LogNotAdopted(ILogger logger, string providerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Custom hostname {Method} returned HTTP {StatusCode} codes {Codes}")]
    private static partial void LogProviderStatus(ILogger logger, string method, int statusCode, string codes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Custom hostname {Method} timed out")]
    private static partial void LogProviderTimedOut(ILogger logger, string method);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Custom hostname {Method} failed: {Reason}")]
    private static partial void LogProviderFailed(ILogger logger, string method, string reason);
}

internal static class CloudflareCustomHostnameRegistration
{
    internal static IServiceCollection AddCloudflareCustomHostnames(this IServiceCollection services, ServerConfig config)
    {
        var settings = CloudflareCustomHostnames.LoadSettings(config);
        services.AddHttpClient(CloudflareCustomHostnames.HttpClientName);
        services.AddSingleton(sp => new CloudflareCustomHostnames(
            settings,
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<CertificateChecks>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<CloudflareCustomHostnames>>()));
        return services;
    }
}
