using System.Text;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class StripeWebhookEndpoint(BillingStore billingStore, StripeAdapter stripe) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/billing/webhook");
        AllowAnonymous();
        Tags("Billing");
        Produces<WebhookReceiptResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(HttpContext.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var rawBody = await reader.ReadToEndAsync(cancellationToken);
        var signature = HttpContext.Request.Headers["Stripe-Signature"].ToString();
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
            WebhookApplied applied => Results.Json(
                new WebhookReceiptResponse(true, applied.EventId, applied.EventType, Duplicate: false),
                BillingJsonContext.Default.WebhookReceiptResponse),
            WebhookAlreadyProcessed duplicate => Results.Json(
                new WebhookReceiptResponse(true, duplicate.EventId, duplicate.EventType, Duplicate: true),
                BillingJsonContext.Default.WebhookReceiptResponse),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
