using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed class QueueClient<T>
{
    private readonly SdkTransport _transport;
    private readonly JsonTypeInfo<T> _typeInfo;
    private readonly string _jobs;
    private readonly string _lease;
    private readonly Func<LeaseJobResponse, HttpResponseMessage, LeaseJobOutcome<T>> _readLease;

    internal QueueClient(SdkTransport transport, string projectId, string name, JsonTypeInfo<T> typeInfo)
    {
        _transport = transport;
        _typeInfo = typeInfo;
        ProjectId = projectId;
        Name = name;
        var path = $"{ProjectsClient.ProjectPath(projectId)}/queues/{SdkPath.Segment(name)}";
        _jobs = $"{path}/jobs";
        _lease = $"{path}/lease";
        _readLease = ReadLease;
    }

    public string ProjectId { get; }

    public string Name { get; }

    public Task<EnqueueJobOutcome> EnqueueAsync(string key, T payload, int delaySeconds = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload is JsonElement { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null })
        {
            return Task.FromResult<EnqueueJobOutcome>((ApiFailure)new ValidationFailed(ApiErrorCodes.InvalidRequest, "Provide a non-null JSON payload."));
        }

        return _transport.SendJsonAsync<QueueJob, EnqueueJobOutcome>(
            HttpMethod.Post, _jobs, JobContent(key, payload, delaySeconds), SdkWireJsonContext.Default.QueueJob,
            static body => body, cancellationToken);
    }

    public Task<GetJobOutcome> GetAsync(string jobId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<QueueJob, GetJobOutcome>(
            JobPath(jobId), SdkWireJsonContext.Default.QueueJob, static body => body, cancellationToken);

    public Task<LeaseJobOutcome<T>> LeaseAsync(int seconds = 30, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<LeaseJobRequest, LeaseJobResponse, LeaseJobOutcome<T>>(
            HttpMethod.Post, _lease, new LeaseJobRequest(seconds), SdkWireJsonContext.Default.LeaseJobRequest,
            SdkWireJsonContext.Default.LeaseJobResponse, _readLease, cancellationToken);

    public Task<CompleteJobOutcome> CompleteAsync(string jobId, string receipt, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<CompleteJobRequest, QueueJob, CompleteJobOutcome>(
            HttpMethod.Post, $"{JobPath(jobId)}/complete", new CompleteJobRequest(receipt), SdkWireJsonContext.Default.CompleteJobRequest,
            SdkWireJsonContext.Default.QueueJob, static body => body, cancellationToken);

    public Task<ReleaseJobOutcome> ReleaseAsync(string jobId, string receipt, int delaySeconds = 0, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<ReleaseJobRequest, QueueJob, ReleaseJobOutcome>(
            HttpMethod.Post, $"{JobPath(jobId)}/release", new ReleaseJobRequest(receipt, delaySeconds), SdkWireJsonContext.Default.ReleaseJobRequest,
            SdkWireJsonContext.Default.QueueJob, static body => body, cancellationToken);

    public Task<CancelJobOutcome> CancelAsync(string jobId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<QueueJob, CancelJobOutcome>(
            $"{JobPath(jobId)}/cancel", SdkWireJsonContext.Default.QueueJob, static body => body, cancellationToken);

    private string JobPath(string jobId) => $"{_jobs}/{SdkPath.Segment(jobId)}";

    private PooledJsonContent JobContent(string key, T payload, int delaySeconds)
    {
        var buffer = new PooledBufferWriter();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Encoder = _typeInfo.Options.Encoder ?? JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                MaxDepth = _typeInfo.Options.MaxDepth,
            }))
            {
                writer.WriteStartObject();
                writer.WriteString("key"u8, key);
                writer.WritePropertyName("payload"u8);
                if (payload is JsonElement element)
                {
                    writer.WriteRawValue(JsonMarshal.GetRawUtf8Value(element));
                }
                else
                {
                    JsonSerializer.Serialize(writer, payload, _typeInfo);
                }
                writer.WriteNumber("delaySeconds"u8, delaySeconds);
                writer.WriteEndObject();
            }
            return new PooledJsonContent(buffer);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private LeaseJobOutcome<T> ReadLease(LeaseJobResponse body, HttpResponseMessage response)
    {
        if (body is { Job: null, Receipt: null, Payload: null, ExpiresAt: null })
        {
            return new NoJobAvailable();
        }

        var status = (int)response.StatusCode;
        var requestId = SdkTransport.RequestIdOf(response);
        if (body is not { Job: { } job, Receipt: { Length: > 0 } receipt, Payload: { } payload, ExpiresAt: { } expires }
            || job.Queue != Name || job.Status != QueueJobStatuses.Leased)
        {
            return (ApiFailure)new UnexpectedResponse(status, ApiErrorCodes.InvalidDocument, "The queue returned an incomplete lease.", requestId);
        }

        if (typeof(T) == typeof(JsonElement))
        {
            return payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? InvalidPayload(status, requestId)
                : new JobLease<T>(job, receipt, Unsafe.As<JsonElement, T>(ref payload), expires);
        }

        try
        {
            return payload.Deserialize(_typeInfo) is { } value
                ? new JobLease<T>(job, receipt, value, expires)
                : InvalidPayload(status, requestId);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            return InvalidPayload(status, requestId);
        }
    }

    private static ApiFailure InvalidPayload(int status, string? requestId) =>
        new UnexpectedResponse(status, ApiErrorCodes.InvalidDocument, "The leased payload does not match the queue type. The lease will expire.", requestId);
}
