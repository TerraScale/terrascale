using System.Text.Json;

namespace TerraScale.Sdk;

public sealed class ProjectEmailClient
{
    private readonly SdkTransport _transport;
    private readonly string _path;
    private readonly QueueClient<JsonElement> _queue;

    internal ProjectEmailClient(SdkTransport transport, string projectId)
    {
        _transport = transport;
        _path = $"{ProjectsClient.ProjectPath(projectId)}/email";
        _queue = new QueueClient<JsonElement>(transport, projectId, "ts-email", SdkWireJsonContext.Default.JsonElement);
    }

    public string ProjectId => _queue.ProjectId;

    public Task<SendEmailOutcome> SendAsync(ProjectEmailRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<ProjectEmailRequest, QueueJob, SendEmailOutcome>(
            HttpMethod.Post, _path, request, SdkWireJsonContext.Default.ProjectEmailRequest,
            SdkWireJsonContext.Default.QueueJob, static body => body, cancellationToken);
    }

    public Task<GetJobOutcome> GetAsync(string jobId, CancellationToken cancellationToken = default) =>
        _queue.GetAsync(jobId, cancellationToken);

    public Task<CancelJobOutcome> CancelAsync(string jobId, CancellationToken cancellationToken = default) =>
        _queue.CancelAsync(jobId, cancellationToken);
}
