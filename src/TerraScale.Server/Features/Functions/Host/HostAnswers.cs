using System.Buffers;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Host;

public static class HostAnswers
{
    public static HostCallResult Value<T>(string kind, T value) => Write(writer =>
    {
        writer.WriteString("kind", kind);
        writer.WritePropertyName("value");
        JsonSerializer.Serialize(writer, value, ServerJson.Options);
    });

    public static HostCallResult Raw(string kind, JsonElement value) => Write(writer =>
    {
        writer.WriteString("kind", kind);
        writer.WritePropertyName("value");
        value.WriteTo(writer);
    });

    public static HostCallResult Ok() => Kind("ok");

    public static HostCallResult Committed() => Kind("committed");

    public static HostCallResult NotFound() => Kind("notFound");

    public static HostCallResult Duplicate() => Kind("duplicate");

    public static HostCallResult Conflict(string message) => Write(writer =>
    {
        writer.WriteString("kind", "conflict");
        writer.WriteString("message", message);
    });

    public static HostCallResult Denied(string capability, string scope, string message) => Write(writer =>
    {
        writer.WriteString("kind", "denied");
        writer.WriteString("capability", capability);
        writer.WriteString("scope", scope);
        writer.WriteString("message", message);
    });

    public static HostCallResult Invalid(string message) => Write(writer =>
    {
        writer.WriteString("kind", "invalid");
        writer.WriteString("message", message);
    });

    public static HostCallResult Unavailable(string message) => Write(writer =>
    {
        writer.WriteString("kind", "unavailable");
        writer.WriteString("message", message);
        writer.WriteBoolean("retryable", true);
    });

    public static HostCallResult Document(StoredDocument document) => Value("document", document);

    public static HostCallResult Documents(QueryResponse response) => Value("documents", response);

    public static HostCallResult Kind(string kind) => Write(writer => writer.WriteString("kind", kind));

    public static HostCallResult Write(Action<Utf8JsonWriter> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        return new HostCallAnswer(buffer.WrittenMemory.ToArray());
    }

    public static HostCallResult Engine(CollectionNotFound missing) => Invalid($"The collection {missing.Name} does not exist.");

    public static HostCallResult Engine(EngineValidationFailure invalid) => Invalid(invalid.Message);

    public static HostCallResult Engine(StorageFailure failure) => Unavailable("The database could not answer right now.");

    public static HostCallResult Engine(UniqueConstraintFailure unique) => Conflict("A unique field already holds this value: " + unique.Detail);

    public static HostCallResult Engine(ForeignKeyFailure foreign) => Invalid("A reference does not match an existing document: " + foreign.Detail);
}
