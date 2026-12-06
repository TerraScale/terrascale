namespace TerraScale.Sdk;

public sealed partial class DatabaseClient
{
    public LiveClient Live(LiveSessionOptions? options = null) => new(this, options ?? new LiveSessionOptions());
}
