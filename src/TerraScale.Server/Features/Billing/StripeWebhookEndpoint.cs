using System.Buffers;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class StripeWebhookEndpoint(
    BillingStore billingStore,
    StripeAdapter stripe,
    BillingEmailService billingEmails,
    PlatformEventBus events,
    TimeProvider timeProvider,
    ILogger<StripeWebhookEndpoint> logger) : EndpointWithoutRequest<IResult>
{
    public const int MaxBodyBytes = 256 * 1024;

    private const string SignatureHeader = "Stripe-Signature";

    private readonly record struct BodyTooLarge;

    private readonly union BodyReadOutcome(string, BodyTooLarge);

    public override void Configure()
    {
        Post("/billing/webhook");
        AllowAnonymous();
        Tags("Billing");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces<WebhookReceiptResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (!stripe.WebhookConfigured)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", "Stripe webhook secret is not configured.");
        }

        var signatures = HttpContext.Request.Headers[SignatureHeader];
        if (signatures.Count != 1 || signatures[0] is not { Length: > 0 } signature)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_signature", "Exactly one Stripe-Signature header is required.");
        }

        if (HttpContext.Request.ContentLength is > MaxBodyBytes)
        {
            return TooLarge();
        }

        if (HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            sizeFeature.MaxRequestBodySize = MaxBodyBytes + 1;
        }

        var body = await ReadBoundedAsync(HttpContext.Request.Body, cancellationToken);
        return body switch
        {
            string rawBody => await VerifyAsync(rawBody, signature, cancellationToken),
            BodyTooLarge => TooLarge(),
        };
    }

    private static IResult TooLarge() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status413PayloadTooLarge,
            "payload_too_large",
            $"Stripe webhook payloads must not exceed {MaxBodyBytes} bytes.");

    private static async ValueTask<BodyReadOutcome> ReadBoundedAsync(Stream body, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>(16 * 1024);
        while (true)
        {
            var memory = buffer.GetMemory(8 * 1024);
            var read = await body.ReadAsync(memory, cancellationToken);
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

    private async ValueTask<IResult> VerifyAsync(string rawBody, string signature, CancellationToken cancellationToken)
    {
        var verified = stripe.VerifyWebhook(rawBody, signature);
        return verified switch
        {
            VerifiedStripeEvent stripeEvent => await ApplyAsync(stripeEvent, cancellationToken),
            StripeNotConfigured nc => RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "billing_not_configured", nc.Message),
            StripeInvalidSignature invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_signature", invalid.Message),
        };
    }

    private async ValueTask<IResult> ApplyAsync(VerifiedStripeEvent stripeEvent, CancellationToken cancellationToken)
    {
        var processed = await billingStore.ProcessWebhookEventAsync(stripeEvent, cancellationToken);
        return processed switch
        {
            WebhookApplied applied => await AppliedAsync(applied),
            WebhookAlreadyProcessed duplicate => Results.Json(
                new WebhookReceiptResponse(true, duplicate.EventId, duplicate.EventType, Duplicate: true),
                ServerJson.Options),
            WebhookRetryLater retry => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "webhook_retry", retry.Reason),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> AppliedAsync(WebhookApplied applied)
    {
        if (applied.Notice is { } notice)
        {
            ReportNotice(notice);
        }

        if (applied.Transition is { } transition)
        {
            events.Publish(new BillingUpdatedEvent(transition.UserId, transition.NewPlanSlug, transition.NewStatus, timeProvider.GetUtcNow()));
            await NotifyAsync(transition, CancellationToken.None);
        }

        return Results.Json(new WebhookReceiptResponse(true, applied.EventId, applied.EventType, Duplicate: false), ServerJson.Options);
    }

    private async ValueTask NotifyAsync(BillingTransition transition, CancellationToken cancellationToken)
    {
        try
        {
            var notified = await billingEmails.NotifyTransitionAsync(transition, cancellationToken);
            switch (notified)
            {
                case BillingEmailsQueued:
                    break;
                case BillingEmailsSkipped skipped:
                    LogEmailSkipped(logger, skipped.Reason);
                    break;
                case SystemStorageError failure:
                    LogEmailSkipped(logger, failure.Message);
                    break;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogEmailFailed(logger, exception);
        }
    }

    private void ReportNotice(SubscriptionNotice notice)
    {
        var (userId, current, other, duplicate) = notice switch
        {
            DuplicateSubscriptionRecorded recorded => (recorded.UserId, recorded.CurrentSubscriptionId, recorded.ReplacedSubscriptionId, true),
            PaidSubscriptionAdopted adopted => (adopted.UserId, adopted.CurrentSubscriptionId, adopted.EndedSubscriptionId ?? "none", false),
        };
        if (duplicate)
        {
            LogDuplicateSubscription(logger, userId, current, other);
        }
        else
        {
            LogPaidSubscriptionAdopted(logger, userId, other, current);
        }
    }

    [LoggerMessage(EventId = 7617, Level = LogLevel.Error, Message = "Account {UserId} holds two live Stripe subscriptions: {CurrentSubscriptionId} is current, {ReplacedSubscriptionId} is recorded as replaced. Cancel and refund {ReplacedSubscriptionId} in Stripe, then clear it from replaced_stripe_subscription_ids")]
    private static partial void LogDuplicateSubscription(ILogger logger, string userId, string currentSubscriptionId, string replacedSubscriptionId);

    [LoggerMessage(EventId = 7618, Level = LogLevel.Error, Message = "Account {UserId}: Stripe subscription {EndedSubscriptionId} ended while {CurrentSubscriptionId} still grants a paid plan; {CurrentSubscriptionId} is now current. Check it before cancelling or refunding it")]
    private static partial void LogPaidSubscriptionAdopted(ILogger logger, string userId, string endedSubscriptionId, string currentSubscriptionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Billing lifecycle email was not queued: {Reason}")]
    private static partial void LogEmailSkipped(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Billing lifecycle email composition failed")]
    private static partial void LogEmailFailed(ILogger logger, Exception exception);
}
