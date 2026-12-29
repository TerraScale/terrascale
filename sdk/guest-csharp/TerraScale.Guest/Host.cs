namespace TerraScale.Guest;

public static class Host
{
    public static DbClient Db { get; } = new("main");
    public static FilesClient Files { get; } = new();
    public static QueuesClient Queues { get; } = new();
    public static JobsClient Jobs { get; } = new();
    public static AuthClient Auth { get; } = new();
    public static SecretsClient Secrets { get; } = new();
    public static HttpFetchClient HttpFetch { get; } = new();
    public static CryptoClient Crypto { get; } = new();
    public static RealtimeClient Realtime { get; } = new();
    public static LogClient Log { get; } = new();

    public static DbClient Database(string bindingName) => new(bindingName);
    public static DbClient TenantDatabase() => new("tenant");
    public static BucketClient Bucket(string bindingName) => new(bindingName);
}
