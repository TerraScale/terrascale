using System.Buffers;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public abstract partial class ProviderWebhookEndpointBase(
    BillingStore billingStore,
    BillingEmailService billingEmails,
    PlatformEventBus events,
    TimeProvider timeProvider,
    ILogger logger) : EndpointWithoutRequest<IResult>
{
    private const int MaxBodyBytes = (int)RequestBodyLimits.StripeWebhookBytes;

    private readonly record struct BodyTooLarge;

    private readonly union BodyReadOutcome(string, BodyTooLarge);

    protected abstract string ProviderPath { get; }

    public override void Configure()
    {
        Post($"/billing/webhook/{ProviderPath}");
        AllowAnonymous();
        Tags("Billing");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<WebhookReceiptResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (HttpContext.Request.ContentLength is > MaxBodyBytes)
        {
            return TooLarge();
        }

        if (HttpContext.Request.ContentLength is null
            && HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            sizeFeature.MaxRequestBodySize = RequestBodyLimits.UploadBytes(MaxBodyBytes);
        }

        var body = await ReadBoundedAsync(HttpContext.Request, cancellationToken);
        return body switch
        {
            string rawBody => await DispatchAsync(rawBody, cancellationToken),
            BodyTooLarge => TooLarge(),
        };
    }

    protected abstract ValueTask<ProviderWebhookOutcome> VerifyAsync(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> query,
        string rawBody,
        CancellationToken cancellationToken);

    private async ValueTask<IResult> DispatchAsync(string rawBody, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in HttpContext.Request.Headers)
        {
            headers[header.Key] = header.Value.ToString();
        }

        if (HttpContext.Items.TryGetValue(RequestIdentity.OriginalHeaderItemKey, out var originalRequestId)
            && originalRequestId is string rawRequestId)
        {
            headers[RequestIdentity.Header] = rawRequestId;
        }

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in HttpContext.Request.Query)
        {
            query[pair.Key] = pair.Value.ToString();
        }

        var verified = await VerifyAsync(headers, query, rawBody, cancellationToken);
        return verified switch
        {
            VerifiedStripeEvent billingEvent => await ApplyAsync(billingEvent, cancellationToken),
            ProviderWebhookIgnored => Results.Json(new WebhookReceiptResponse(true, string.Empty, "ignored", Duplicate: false), ServerJson.Options),
            ProviderNotConfigured nc => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", nc.Message),
            ProviderWebhookInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_signature", invalid.Message),
            ProviderApiFailure failure => RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", failure.Message),
            BillingStorageError storage => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", storage.Message),
        };
    }

    private async ValueTask<IResult> ApplyAsync(VerifiedStripeEvent billingEvent, CancellationToken cancellationToken)
    {
        var processed = await billingStore.ProcessWebhookEventAsync(billingEvent, cancellationToken);
        return processed switch
        {
            WebhookApplied applied => await AppliedAsync(applied),
            WebhookAlreadyProcessed duplicate => Results.Json(
                new WebhookReceiptResponse(true, duplicate.EventId, duplicate.EventType, Duplicate: true), ServerJson.Options),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> AppliedAsync(WebhookApplied applied)
    {
        if (applied.Transition is { } transition)
        {
            events.Publish(new BillingUpdatedEvent(transition.UserId, transition.NewPlanSlug, transition.NewStatus, timeProvider.GetUtcNow()));
            await NotifyAsync(transition);
        }

        return Results.Json(new WebhookReceiptResponse(true, applied.EventId, applied.EventType, Duplicate: false), ServerJson.Options);
    }

    private async ValueTask NotifyAsync(BillingTransition transition)
    {
        try
        {
            _ = await billingEmails.NotifyTransitionAsync(transition, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogEmailFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Billing lifecycle email composition failed")]
    private static partial void LogEmailFailed(ILogger logger, Exception exception);

    private static IResult TooLarge() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status413PayloadTooLarge,
            "payload_too_large",
            $"Billing webhook payloads must not exceed {MaxBodyBytes} bytes.");

    private static async ValueTask<BodyReadOutcome> ReadBoundedAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>((int)(request.ContentLength ?? 8192) + 1);
        while (true)
        {
            var memory = buffer.GetMemory();
            var capacity = Math.Min(memory.Length, MaxBodyBytes + 1 - buffer.WrittenCount);
            var read = await request.Body.ReadAsync(memory[..capacity], cancellationToken);
            if (read == 0)
            {
                return Encoding.UTF8.GetString(buffer.WrittenSpan);
            }

            buffer.Advance(read);
            if (buffer.WrittenCount > MaxBodyBytes)
            {
                return new BodyTooLarge();
            }
        }
    }
}

public sealed class InfinitePayWebhookEndpoint(
    PlatformPaymentProviders providers,
    BillingStore billingStore,
    BillingEmailService billingEmails,
    PlatformEventBus events,
    TimeProvider timeProvider,
    ILogger<InfinitePayWebhookEndpoint> logger)
    : ProviderWebhookEndpointBase(billingStore, billingEmails, events, timeProvider, logger)
{
    protected override string ProviderPath => PaymentProviderIds.InfinitePay;

    protected override ValueTask<ProviderWebhookOutcome> VerifyAsync(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> query,
        string rawBody,
        CancellationToken cancellationToken) =>
        providers.VerifyInfinitePayWebhookAsync(rawBody, cancellationToken);
}

public sealed class MercadoPagoWebhookEndpoint(
    PlatformPaymentProviders providers,
    BillingStore billingStore,
    BillingEmailService billingEmails,
    PlatformEventBus events,
    TimeProvider timeProvider,
    ILogger<MercadoPagoWebhookEndpoint> logger)
    : ProviderWebhookEndpointBase(billingStore, billingEmails, events, timeProvider, logger)
{
    protected override string ProviderPath => PaymentProviderIds.MercadoPago;

    protected override ValueTask<ProviderWebhookOutcome> VerifyAsync(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> query,
        string rawBody,
        CancellationToken cancellationToken) =>
        providers.VerifyMercadoPagoWebhookAsync(headers, query, rawBody, cancellationToken);
}

public sealed class PolarWebhookEndpoint(
    PlatformPaymentProviders providers,
    BillingStore billingStore,
    BillingEmailService billingEmails,
    PlatformEventBus events,
    TimeProvider timeProvider,
    ILogger<PolarWebhookEndpoint> logger)
    : ProviderWebhookEndpointBase(billingStore, billingEmails, events, timeProvider, logger)
{
    protected override string ProviderPath => PaymentProviderIds.Polar;

    protected override ValueTask<ProviderWebhookOutcome> VerifyAsync(
        IReadOnlyDictionary<string, string> headers,
        IReadOnlyDictionary<string, string> query,
        string rawBody,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(providers.VerifyPolarWebhook(headers, rawBody));
}
