using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private const string InvoiceReviewsCol = "invoice_reviews";

    private readonly record struct ReviewQueued;
    private readonly union ReviewQueueOutcome(ReviewQueued, BillingStorageError);

    private async ValueTask<ReviewQueueOutcome> QueueInvoiceReviewAsync(
        VerifiedStripeEvent stripeEvent, InvoiceReview invoice, CancellationToken cancellationToken)
    {
        var payload = BuildObject(writer =>
        {
            writer.WriteString("stripe_invoice_id", invoice.InvoiceId);
            writer.WriteString("stripe_event_id", stripeEvent.Id);
            writer.WriteBoolean("live_mode", invoice.LiveMode);
            writer.WriteNumber("total_minor", invoice.Total);
            writer.WriteNumber("paid_minor", invoice.AmountPaid);
            WriteOptional(writer, "currency", invoice.Currency);
            WriteOptional(writer, "event_at", stripeEvent.Created);
            writer.WriteString("review_status", "pending");
        });
        var inserted = await engine.InsertDocumentAsync(Db, InvoiceReviewsCol, payload, EventDocId(invoice.InvoiceId), cancellationToken);
        return inserted switch
        {
            StoredDocument => new ReviewQueued(),
            UniqueConstraintFailure => new ReviewQueued(),
            ForeignKeyFailure fk => Failed(fk),
            CollectionNotFound nf => Failed(nf),
            DocumentNotFound dnf => Failed(dnf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }
}
