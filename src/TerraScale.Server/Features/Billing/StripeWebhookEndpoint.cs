using System.Buffers;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class StripeWebhookEndpoint(
    BillingStore billingStore,
    StripeAdapter stripe,
    BillingEmailService billingEmails,
    DeletedAccountBilling deletedAccounts,
    PlatformEventBus events,
    TimeProvider timeProvider,
    ILogger<StripeWebhookEndpoint> logger) : EndpointWithoutRequest<IResult>
{
    public const int MaxBodyBytes = (int)RequestBodyLimits.StripeWebhookBytes;

    private const string SignatureHeader = "Stripe-Signature";

    private readonly record struct BodyRead(byte[] Buffer, int Length);

    private readonly record struct BodyTooLarge;

    private readonly union BodyReadOutcome(BodyRead, BodyTooLarge);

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
        Produces<ApiError>(StatusCodes.Status502BadGateway);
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

        if (HttpContext.Request.ContentLength is null
            && HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            sizeFeature.MaxRequestBodySize = RequestBodyLimits.UploadBytes(MaxBodyBytes);
        }

        var body = await ReadBoundedAsync(HttpContext.Request, cancellationToken);
        return body switch
        {
            BodyRead read => await VerifyPooledAsync(read, signature, cancellationToken),
            BodyTooLarge => TooLarge(),
        };
    }

    private static IResult TooLarge() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status413PayloadTooLarge,
            "payload_too_large",
            $"Stripe webhook payloads must not exceed {MaxBodyBytes} bytes.");

    private static async ValueTask<BodyReadOutcome> ReadBoundedAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var initialSize = request.ContentLength is > 0 and <= MaxBodyBytes
            ? (int)request.ContentLength + 1
            : 8192;
        byte[]? rented = ArrayPool<byte>.Shared.Rent(Math.Min(initialSize, MaxBodyBytes + 1));
        var written = 0;
        try
        {
            while (true)
            {
                if (written == rented.Length)
                {
                    var grown = ArrayPool<byte>.Shared.Rent(Math.Min(rented.Length * 2, MaxBodyBytes + 1));
                    rented.AsSpan(0, written).CopyTo(grown);
                    ArrayPool<byte>.Shared.Return(rented);
                    rented = grown;
                }

                var remaining = Math.Min(rented.Length - written, MaxBodyBytes + 1 - written);
                var read = await request.Body.ReadAsync(rented.AsMemory(written, remaining), cancellationToken);
                if (read == 0)
                {
                    var completed = rented;
                    rented = null;
                    return new BodyRead(completed, written);
                }

                written += read;
                if (written > MaxBodyBytes)
                {
                    return new BodyTooLarge();
                }
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private async ValueTask<IResult> VerifyPooledAsync(BodyRead read, string signature, CancellationToken cancellationToken)
    {
        VerifyWebhookOutcome verified;
        try
        {
            verified = stripe.VerifyWebhook(read.Buffer.AsMemory(0, read.Length), signature);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(read.Buffer);
        }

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
            WebhookApplied applied => await AppliedAsync(applied, cancellationToken),
            WebhookAlreadyProcessed duplicate => await SettledAsync(
                duplicate.EventId,
                duplicate.Notices,
                Results.Json(new WebhookReceiptResponse(true, duplicate.EventId, duplicate.EventType, Duplicate: true), ServerJson.Options),
                cancellationToken),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> AppliedAsync(WebhookApplied applied, CancellationToken cancellationToken)
    {
        if (applied.Transition is { } transition)
        {
            events.Publish(new BillingUpdatedEvent(transition.UserId, transition.NewPlanSlug, transition.NewStatus, timeProvider.GetUtcNow()));
            await NotifyAsync(transition, CancellationToken.None);
        }

        return await SettledAsync(
            applied.EventId,
            applied.Notices,
            Results.Json(new WebhookReceiptResponse(true, applied.EventId, applied.EventType, Duplicate: false), ServerJson.Options),
            cancellationToken);
    }

    private async ValueTask<IResult> SettledAsync(string eventId, IReadOnlyList<SubscriptionNotice> notices, IResult received, CancellationToken cancellationToken)
    {
        var result = received;
        foreach (var notice in notices)
        {
            var unsettled = notice switch
            {
                SubscriptionOfMissingAccount missing => Unsettled(await deletedAccounts.SettleAsync(missing, eventId, cancellationToken)),
                DuplicatePaidSubscriptions duplicate => Logged(() => LogDuplicateSubscription(logger, duplicate.UserId, duplicate.KeptSubscriptionId, duplicate.DuplicateSubscriptionId)),
                UnrecognizedSubscriptionPlan unrecognized => Logged(() => LogUnrecognizedPlan(logger, unrecognized.SubscriptionId, unrecognized.Reference)),
                UnattributedSubscriptionEvent unattributed => Logged(() => LogUnattributedEvent(logger, eventId, unattributed.SubscriptionId, unattributed.CustomerId)),
            };
            result = unsettled ?? result;
        }

        return result;
    }

    private static IResult? Unsettled(DeletedSettleOutcome settled) =>
        settled switch
        {
            DeletedAccountSettled => null,
            DeletedAccountUnsettled { StorageFailed: true } failed => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failed.Reason),
            DeletedAccountUnsettled failed => RequestAuth.ErrorResult(StatusCodes.Status502BadGateway, "billing_provider_error", failed.Reason),
        };

    private static IResult? Logged(Action log)
    {
        log();
        return null;
    }

    private async ValueTask NotifyAsync(BillingTransition transition, CancellationToken cancellationToken)
    {
        try
        {
            var notified = await billingEmails.NotifyTransitionAsync(transition, cancellationToken);
            var skipped = notified switch
            {
                BillingEmailsQueued => null,
                BillingEmailsSkipped reason => reason.Reason,
                SystemStorageError failure => failure.Message,
            };
            if (skipped is { } reasonText)
            {
                LogEmailSkipped(logger, reasonText);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogEmailFailed(logger, exception);
        }
    }

    [LoggerMessage(EventId = 7617, Level = LogLevel.Error, Message = "Account {UserId} pays for two Stripe subscriptions that both grant a paid plan: {KeptSubscriptionId} sets the plan and {DuplicateSubscriptionId} is a duplicate. TerraScale never cancels either; deciding on a refund is an owner action in Stripe")]
    private static partial void LogDuplicateSubscription(ILogger logger, string userId, string keptSubscriptionId, string duplicateSubscriptionId);

    [LoggerMessage(EventId = 7618, Level = LogLevel.Error, Message = "Stripe subscription {SubscriptionId} grants a paid status but its price or plan {Reference} matches no TerraScale plan; it keeps the plan it last resolved, or grants nothing when it never resolved one. Map the Stripe price to a plan")]
    private static partial void LogUnrecognizedPlan(ILogger logger, string subscriptionId, string reference);

    [LoggerMessage(EventId = 7696, Level = LogLevel.Error, Message = "Stripe event {StripeEventId} for subscription {SubscriptionId} on customer {CustomerId} carries no userId metadata, no account holds the subscription and more than one account carries that customer, so the event was stored for none of them. Set the userId metadata of the subscription in Stripe to the account it belongs to")]
    private static partial void LogUnattributedEvent(ILogger logger, string stripeEventId, string subscriptionId, string customerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Billing lifecycle email was not queued: {Reason}")]
    private static partial void LogEmailSkipped(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Billing lifecycle email composition failed")]
    private static partial void LogEmailFailed(ILogger logger, Exception exception);
}
