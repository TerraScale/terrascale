using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private const string StripeUsage = "stripe_usage";

    private string UsageKey(string subscription, string period, string component) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{(config.PreviewUsageBilling ? "preview" : "stripe")}:{subscription}:{period}:{component}")));

    private void MeterFields(Utf8JsonWriter writer, string subscription, string period, string kind, long quantity)
    {
        writer.WriteString("subscription_id", subscription);
        writer.WriteString("period", period);
        writer.WriteString("kind", ModeKind(kind));
        writer.WriteNumber("quantity", quantity);
    }

    private async ValueTask<RequestsIncrementOutcome> CommitMeterAsync(
        string projectId, string period, string batch, OriginUsage delta, string bucketId,
        StoredDocument? bucket, CancellationToken ct)
    {
        var payload = BuildObject(writer =>
        {
            if (bucket is null)
            {
                writer.WriteString("project_id", projectId);
                writer.WriteString("period", period);
                writer.WriteString("node_id", engine.NodeId);
            }
            WriteUsage(writer, bucket?.Data, delta);
            writer.WriteString(AppliedBatchField, batch);
        });

        if (delta.Requests > 0 && !PlatformIdentity.IsPlatformProject(projectId))
        {
            var overrides = await LoadProjectPlanOverridesAsync(ct);
            if (overrides is BillingStorageError overrideError)
            {
                return overrideError;
            }

            var hasOverride = overrides is System.Collections.Frozen.FrozenDictionary<string, ProjectPlanOverrideRecord> overrideMap
                && overrideMap.ContainsKey(projectId);
            if (!hasOverride)
            {
                var owner = await ResolveProjectOwnerAsync(projectId, ct);
                if (owner is BillingStorageError error)
                {
                    return error;
                }
                if (owner is ProjectOwner project)
                {
                    var ownerId = delta.OwnerId is { Length: > 0 } requestOwner ? requestOwner : project.OwnerId;
                    var ownerMeter = await OwnerMeterAsync(ownerId, period, bucketId, delta.Requests, batch, ct);
                    if (ownerMeter is BillingStorageError meterError)
                    {
                        return meterError;
                    }

                    List<TransactionOperation> operations =
                    [
                        new(bucket is null ? TransactionOpKind.Create : TransactionOpKind.Update, UsageRequestsCol, bucketId, payload),
                        ownerMeter switch
                        {
                            TransactionOperation operation => operation,
                            BillingStorageError => throw new InvalidOperationException(),
                        },
                    ];
                    if (config.AutomaticUsageBilling || config.PreviewUsageBilling)
                    {
                        var account = await ReadAccountBillingAsync(ownerId, ct);
                        if (account is BillingStorageError failure)
                        {
                            return failure;
                        }
                        if (account is AccountBilling { IsPlatformOwner: false, Effective.Slug: "enterprise", Subscription.StripeSubscriptionId: { } subscription } billing
                            && PaymentProviderIds.IsStripeSubscription(subscription)
                            && (EligibleUsage(billing) || MeterableEnterprise(billing)))
                        {
                            var id = UsageKey(subscription, period, bucketId);
                            var prior = await ReadMeterAsync(id, ct);
                            if (prior is BillingStorageError readError)
                            {
                                return readError;
                            }

                            var count = prior is StoredDocument doc ? RequiredLong(doc.Data, "quantity") : 0;
                            var meter = BuildObject(writer =>
                            {
                                MeterFields(writer, subscription, period, "requests", count + delta.Requests);
                                writer.WriteString("user_id", ownerId);
                                writer.WriteString("customer_id", billing.Subscription.StripeCustomerId);
                            });
                            operations.Add(new(TransactionOpKind.Upsert, StripeUsage, id, meter));
                        }
                    }

                    return await CommitTrafficAsync(projectId, period, operations, ct);
                }
                return new RequestsProjectGone(projectId);
            }
        }

        var write = bucket is null
            ? await engine.InsertDocumentAsync(Db, UsageRequestsCol, payload, bucketId, ct)
            : await engine.UpdateDocumentAsync(Db, UsageRequestsCol, bucketId, payload, partial: true, cancellationToken: ct);
        return await ToRequestsOutcomeAsync(projectId, period, write, ct);
    }

    private async ValueTask<RequestsIncrementOutcome> CommitTrafficAsync(
        string projectId, string period, List<TransactionOperation> operations, CancellationToken ct)
    {
        var result = await engine.ExecuteTransactionAsync(Db, new TransactionRequest(operations), ct);
        return result switch
        {
            TransactionResponse => new MonthlyRequestsRecorded(projectId, period, operations[0].Data!.Value.GetProperty("requests_count").GetInt64()),
            ForeignKeyFailure fk => await ProjectGoneOrFailedAsync(projectId, fk, ct),
            EngineValidationFailure v => new RequestsRejected(v.Message),
            UniqueConstraintFailure u => Failed(u),
            DocumentNotFound nf => Failed(nf),
            CollectionNotFound nf => Failed(nf),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<SubscriptionDocOutcome> ReadMeterAsync(string id, CancellationToken ct) =>
        await engine.GetDocumentAsync(Db, StripeUsage, id, cancellationToken: ct) switch
        {
            StoredDocument doc => doc,
            DocumentNotFound => new BillingNotFound("Usage record not found."),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };

    private string ModeKind(string kind) => config.PreviewUsageBilling ? $"preview_{kind}" : kind;

    private async ValueTask<BillingStorageError?> SampleStorageAsync(SubscriptionInfo sub, DateTimeOffset now, bool primary, CancellationToken ct)
    {
        var period = PeriodFor(now);
        var id = UsageKey(sub.StripeSubscriptionId!, period, FormattableString.Invariant($"storage-{now:ddHH}-{config.Region}"));
        var prior = await ReadMeterAsync(id, ct);
        if (prior is StoredDocument)
        {
            return null;
        }
        if (prior is BillingStorageError error)
        {
            return error;
        }
        var projects = await ListUnoverriddenCustomerProjectIdsAsync(sub.UserId, ct);
        return projects switch
        {
            string[] ids => await storageMeter.MeasureAsync(ids, (config.Region, primary), ct) switch
            {
                IReadOnlyDictionary<string, ProjectStorage> measured when timeProvider.GetUtcNow().ToUnixTimeSeconds() / 3600 == now.ToUnixTimeSeconds() / 3600 =>
                    await AddMeterAsync(id, BuildObject(writer =>
                    {
                        MeterFields(writer, sub.StripeSubscriptionId!, period, "storage",
                            measured.Values.Sum(x => primary ? x.TotalBytes : x.Databases.DatabaseBytes));
                        writer.WriteString("user_id", sub.UserId);
                        writer.WriteString("customer_id", sub.StripeCustomerId);
                    }), ct),
                IReadOnlyDictionary<string, ProjectStorage> => null,
                BillingStorageError failure => failure,
            },
            BillingStorageError failure => failure,
        };
    }

    private async ValueTask<BillingStorageError?> AddMeterAsync(string id, JsonElement fields, CancellationToken ct) =>
        await engine.InsertDocumentAsync(Db, StripeUsage, fields, id, ct) switch
        {
            StoredDocument => null,
            UniqueConstraintFailure => null,
            ForeignKeyFailure fk => Failed(fk),
            DocumentNotFound nf => Failed(nf),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
}
