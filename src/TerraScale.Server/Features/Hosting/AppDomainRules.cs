using System.Collections.Frozen;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting;

internal static class AppDomainRules
{
    internal const string ChallengeLabel = "_terrascale-challenge";
    internal const string ValuePrefix = "terrascale-domain-verification=";
    internal const int RecordTtl = 300;
    internal const int MaxPerProject = 500;

    private static readonly FrozenSet<string> SpecialUseSuffixes = FrozenSet.Create(
        StringComparer.Ordinal,
        "localhost", "local", "internal", "test", "example", "invalid", "onion", "arpa", "alt",
        "lan", "home", "corp", "intranet", "private", "localdomain", "home.arpa");

    private static readonly FrozenSet<string> ReservedZones = FrozenSet.Create(
        StringComparer.Ordinal,
        "terrascale.tech", "example.com", "example.net", "example.org");

    private static readonly FrozenSet<string> PublicSuffixes = FrozenSet.Create(
        StringComparer.Ordinal,
        "co.uk", "org.uk", "me.uk", "ltd.uk", "plc.uk", "net.uk", "sch.uk", "ac.uk", "gov.uk", "nhs.uk", "police.uk",
        "com.au", "net.au", "org.au", "edu.au", "gov.au", "asn.au", "id.au",
        "co.nz", "net.nz", "org.nz", "govt.nz", "ac.nz",
        "co.jp", "ne.jp", "or.jp", "ac.jp", "go.jp", "gr.jp", "lg.jp", "ed.jp",
        "com.br", "net.br", "org.br", "gov.br", "edu.br",
        "com.cn", "net.cn", "org.cn", "gov.cn", "edu.cn",
        "co.in", "net.in", "org.in", "firm.in", "gen.in", "ind.in", "gov.in", "ac.in", "edu.in",
        "co.za", "org.za", "gov.za", "ac.za", "web.za", "net.za",
        "com.mx", "org.mx", "gob.mx", "net.mx", "edu.mx",
        "co.kr", "or.kr", "ne.kr", "go.kr", "ac.kr",
        "co.il", "org.il", "ac.il", "gov.il",
        "co.id", "or.id", "ac.id", "go.id", "web.id",
        "co.th", "in.th", "ac.th", "go.th",
        "com.ar", "com.tr", "com.tw", "com.hk", "com.sg", "com.my", "com.ph", "com.pk", "com.ng", "com.eg",
        "com.sa", "com.vn", "com.ua", "com.pl", "com.co", "com.pe", "com.ve", "com.uy", "com.ec",
        "github.io", "githubusercontent.com", "gitlab.io", "bitbucket.io", "codeberg.page", "sourceforge.io",
        "vercel.app", "now.sh", "netlify.app", "netlify.com", "pages.dev", "workers.dev", "r2.dev",
        "trycloudflare.com", "cloudflareaccess.com", "herokuapp.com", "herokudns.com", "firebaseapp.com",
        "web.app", "appspot.com", "run.app", "translate.goog", "azurewebsites.net", "azurestaticapps.net",
        "azureedge.net", "azurefd.net", "cloudapp.net", "cloudfront.net", "amazonaws.com",
        "elasticbeanstalk.com", "blogspot.com", "wordpress.com", "wixsite.com", "squarespace.com",
        "myshopify.com", "fly.dev", "onrender.com", "railway.app", "glitch.me", "repl.co", "replit.app",
        "surge.sh", "ngrok.io", "ngrok.app", "ngrok-free.app", "duckdns.org", "no-ip.org", "ddns.net",
        "dynv6.net", "afraid.org", "deno.dev", "supabase.co", "ondigitalocean.app", "readthedocs.io",
        "neocities.org", "carrd.co", "webflow.io", "framer.app", "framer.website", "notion.site");

    internal static string? NormalizeHost(string? value, out string error)
    {
        error = "Use a hostname you control, such as app.example.com or *.example.com.";
        var host = value?.Trim().ToLowerInvariant();
        if (host is not { Length: > 0 and <= 253 })
        {
            return null;
        }
        if (host[^1] == '.')
        {
            host = host[..^1];
        }
        var wildcard = host.StartsWith("*.", StringComparison.Ordinal);
        var zone = wildcard ? host[2..] : host;
        if (zone.Contains('*') || IPAddress.TryParse(zone, out _) || !AppOrigins.IsValidDomain(zone) || zone == "localhost")
        {
            return null;
        }
        var labels = zone.Split('.');
        if (labels.Length < 2)
        {
            return null;
        }
        if (SpecialUseSuffixes.Contains(labels[^1]) || SpecialUseSuffixes.Contains(string.Join('.', labels[^2..])))
        {
            error = "Reserved and special-use domains such as .local, .internal and .test cannot route to hosted apps.";
            return null;
        }
        if (ReservedZones.Any(reserved => InZone(zone, reserved) || InZone(reserved, zone)))
        {
            error = "TerraScale platform and documentation domains cannot route to hosted apps.";
            return null;
        }
        if (PublicSuffixes.Contains(zone))
        {
            error = "Public suffixes and shared hosting domains cannot be claimed. Use a domain registered to you.";
            return null;
        }
        return wildcard ? "*." + zone : zone;
    }

    internal static string? NormalizePath(string? value)
    {
        var path = string.IsNullOrWhiteSpace(value) ? "/" : value.Trim();
        if (path == "/")
        {
            return path;
        }
        return path is { Length: >= 2 and <= 1024 } && path[0] == '/'
            && path[1..].Split('/').All(static part => part.Length > 0 && part[0] != '_'
                && part.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            ? path
            : null;
    }

    internal static string Zone(string host) => host.StartsWith("*.", StringComparison.Ordinal) ? host[2..] : host;

    internal static string ChallengeName(string host) => ChallengeLabel + "." + Zone(host);

    internal static string RecordValue(string token) => ValuePrefix + token;

    internal static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));

    internal static bool IsToken(string? value) =>
        value is { Length: 40 } && value.All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    internal static string RecordId(string projectId, string host, string path) => Hash("route\n" + projectId + "\n" + host + "\n" + path);

    internal static string ClaimId(string host) => Hash("host\n" + host);

    internal static bool InZone(string host, string zone) =>
        host == zone || host.EndsWith("." + zone, StringComparison.Ordinal);

    internal static AppDomainDnsRecord Record(string host, string token) =>
        new("TXT", ChallengeName(host), RecordValue(token), RecordTtl);

    internal static IReadOnlyList<string> Instructions(string host, string path, string token, string status)
    {
        var name = ChallengeName(host);
        var value = RecordValue(token);
        var zone = Zone(host);
        var traffic = host.StartsWith("*.", StringComparison.Ordinal)
            ? $"Point the wildcard *.{zone} at the edge or proxy your TerraScale operator gave you, with a CNAME record or A and AAAA records."
            : $"Point {host} at the edge or proxy your TerraScale operator gave you, with a CNAME record or A and AAAA records. A zone apex such as {zone} needs A and AAAA records or a provider that flattens CNAME records.";
        if (status == AppDomainStatuses.Verified)
        {
            return
            [
                $"Ownership of {host} is verified. Keep the TXT record {name} = \"{value}\" published so another project cannot take over the host.",
                traffic,
                $"Requests to https://{host}{(path == "/" ? "/" : path)} reach the app once HTTPS is ready for this host.",
            ];
        }
        return
        [
            $"Sign in to the DNS provider that hosts {zone}.",
            $"Create a TXT record whose full name is {name}. If the provider adds the domain for you, enter only the part before the domain you registered, for example {RelativeExample(zone)}.",
            $"Set the TXT value to exactly {value} and use a TTL of {RecordTtl} seconds or the provider's lowest setting. Keep any existing TXT records.",
            $"Wait until both dig +short TXT {name} @1.1.1.1 and dig +short TXT {name} @8.8.8.8 print the value, then call POST /projects/{{projectId}}/app-domains/{{id}}/verify.",
            traffic,
            "Verification proves ownership only. HTTPS readiness is reported separately in the https field.",
        ];
    }

    private static string RelativeExample(string zone)
    {
        var labels = zone.Split('.');
        return labels.Length <= 2
            ? $"{ChallengeLabel} for {zone}"
            : $"{ChallengeLabel}.{string.Join('.', labels[..^2])} for {string.Join('.', labels[^2..])}";
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
}
