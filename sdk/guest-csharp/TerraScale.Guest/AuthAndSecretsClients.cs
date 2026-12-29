using System.Text.Json;

namespace TerraScale.Guest;

public sealed record SessionInfo(RequestUser? User, RequestTenant? Tenant);
public sealed record FeatureFlag(bool Enabled, JsonElement Value);
public sealed record SecretValue(string Value);

public readonly union SessionResult(SessionInfo, HostError);
public readonly union FeatureResult(FeatureFlag, HostError);
public readonly union SecretResult(SecretValue, HostError);

public sealed class AuthClient
{
    public SessionResult Session()
    {
        return GuestAbi.Call(HostModule.Auth, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "session");
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new SessionInfo(
                AppRequest.ParseUser(ok.Result),
                AppRequest.ParseTenant(ok.Result)),
            HostError err => err,
        };
    }

    public FeatureResult Feature(string key)
    {
        return GuestAbi.Call(HostModule.Auth, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "feature");
            w.WriteString("key", key);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new FeatureFlag(
                GuestJson.GetBool(ok.Result, "enabled"),
                GuestJson.GetElement(ok.Result, "value")),
            HostError err => err,
        };
    }
}

public sealed class SecretsClient
{
    public SecretResult Get(string name)
    {
        return GuestAbi.Call(HostModule.Secrets, w =>
        {
            w.WriteStartObject();
            w.WriteString("op", "get");
            w.WriteString("name", name);
            w.WriteEndObject();
        }) switch
        {
            HostRawOk ok => new SecretValue(GuestJson.GetString(ok.Result, "value")),
            HostError err => err,
        };
    }
}
