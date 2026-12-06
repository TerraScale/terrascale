namespace TerraScale.Sdk;

public sealed class WebhooksClient
{
    private readonly SdkTransport _transport;
    private readonly string _path;

    internal WebhooksClient(SdkTransport transport, string? projectId)
    {
        _transport = transport;
        ProjectId = projectId ?? string.Empty;
        _path = projectId is { Length: > 0 } scoped ? $"{ProjectsClient.ProjectPath(scoped)}/webhooks" : "webhooks";
    }

    public string ProjectId { get; }

    public Task<CreateWebhookOutcome> CreateAsync(CreateWebhookRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<CreateWebhookRequest, CreatedWebhookResponse, CreateWebhookOutcome>(
            HttpMethod.Post,
            _path,
            request,
            SdkWireJsonContext.Default.CreateWebhookRequest,
            SdkWireJsonContext.Default.CreatedWebhookResponse,
            static body => body,
            cancellationToken);
    }

    public Task<ListWebhooksOutcome> ListAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<WebhookListResponse, ListWebhooksOutcome>(_path, SdkWireJsonContext.Default.WebhookListResponse, static body => body.Webhooks, cancellationToken);

    public Task<GetWebhookOutcome> GetAsync(string webhookId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<WebhookInfo, GetWebhookOutcome>(WebhookPath(webhookId), SdkWireJsonContext.Default.WebhookInfo, static body => body, cancellationToken);

    public Task<UpdateWebhookOutcome> UpdateAsync(
        string webhookId,
        UpdateWebhookRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<UpdateWebhookRequest, WebhookInfo, UpdateWebhookOutcome>(
            HttpMethod.Patch,
            WebhookPath(webhookId),
            request,
            SdkWireJsonContext.Default.UpdateWebhookRequest,
            SdkWireJsonContext.Default.WebhookInfo,
            static body => body,
            cancellationToken);
    }

    public Task<DeleteWebhookOutcome> DeleteAsync(string webhookId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<WebhookDeletedResponse, DeleteWebhookOutcome>(WebhookPath(webhookId), SdkWireJsonContext.Default.WebhookDeletedResponse, static body => body, cancellationToken);

    public Task<TestWebhookOutcome> TestAsync(string webhookId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<WebhookDeliveryInfo, TestWebhookOutcome>($"{WebhookPath(webhookId)}/test", SdkWireJsonContext.Default.WebhookDeliveryInfo, static body => body, cancellationToken);

    public Task<ListWebhookDeliveriesOutcome> ListDeliveriesAsync(
        string webhookId,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return _transport.GetAsync<WebhookDeliveryListResponse, ListWebhookDeliveriesOutcome>(
            SdkPath.WithQuery(
                $"{WebhookPath(webhookId)}/deliveries",
                ("limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            SdkWireJsonContext.Default.WebhookDeliveryListResponse,
            static body => body.Deliveries,
            cancellationToken);
    }

    public Task<ListPageOutcome<WebhookDeliveryInfo>> ListDeliveriesPageAsync(
        string webhookId,
        int limit = 50,
        string? before = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return _transport.GetAsync<WebhookDeliveryListResponse, ListPageOutcome<WebhookDeliveryInfo>>(
            SdkPath.WithQuery(
                $"{WebhookPath(webhookId)}/deliveries",
                ("limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("before", before)),
            SdkWireJsonContext.Default.WebhookDeliveryListResponse,
            static body => new ItemPage<WebhookDeliveryInfo>(body.Deliveries, body.NextCursor),
            cancellationToken);
    }

    public Task<RotateWebhookSecretOutcome> RotateSecretAsync(string webhookId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<RotatedWebhookSecret, RotateWebhookSecretOutcome>(
            $"{WebhookPath(webhookId)}/rotate-secret",
            SdkWireJsonContext.Default.RotatedWebhookSecret,
            static body => body,
            cancellationToken);

    public Task<RedeliverWebhookOutcome> RedeliverAsync(string webhookId, string deliveryId, CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<WebhookDeliveryInfo, RedeliverWebhookOutcome>(
            $"{WebhookPath(webhookId)}/deliveries/{SdkPath.Segment(deliveryId)}/redeliver",
            SdkWireJsonContext.Default.WebhookDeliveryInfo,
            static body => body,
            cancellationToken);

    private string WebhookPath(string webhookId) => $"{_path}/{SdkPath.Segment(webhookId)}";
}
