using System.Globalization;
using TerraScale.Engine;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private static readonly string[] AccountCollections =
        ["users", "sessions", "auth_ledger", "oauth_refresh_tokens", "oauth_authorizations", "oauth_tokens", "api_key_ledger", "project_members", "subscriptions"];

    public async ValueTask<MigrationOutcome> VerifyAsync(CancellationToken cancellationToken) =>
        await RunAsync(
            Open("verify", static journal =>
                journal.Phase is MigrationPhase.Backfilled or MigrationPhase.Verified
                    ? null
                    : $"Verification runs after the backfill and before cutover; the run is {journal.Phase}."),
            journal => VerifyCoreAsync(journal, cancellationToken));

    private async ValueTask<MigrationOutcome> VerifyCoreAsync(MigrationJournal journal, CancellationToken cancellationToken)
    {
        var fenced = FenceHeldByRun(journal) is null;
        var before = await LastSeqAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken);
        var (sourceSeq, seqFailure) = Split(before);
        if (seqFailure is not null)
        {
            return new MigrationFailed("verify", seqFailure);
        }

        var captured = await CaptureAsync(journal, sourceSeq, cancellationToken);
        var (capturedJournal, captureFailure) = Split(captured);
        if (capturedJournal is null)
        {
            return new MigrationFailed("verify", captureFailure ?? "Catchup failed.");
        }

        var current = capturedJournal;

        var checks = new List<MigrationCheck>
        {
            fenced ? Pass("fence", "held by this run") : Fail("fence", "not held; verification is recorded for cutover only under the fence"),
            Pass("catchup", $"document changes captured through seq {Count(current.CaptureSeq)}; source at seq {Count(sourceSeq)}"),
        };
        foreach (var databaseKey in (string[])[PlatformMigrationLayout.AuthDb, PlatformMigrationLayout.SystemDb])
        {
            checks.Add(await SettleDeferredAsync(Staging, databaseKey, cancellationToken));
        }

        var listed = await ListCollectionsAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken);
        var (legacy, listFailure) = Split(listed);
        if (listFailure is not null)
        {
            return new MigrationFailed("verify", listFailure);
        }

        checks.Add(await SplitSchemaCheckAsync(legacy, Staging, cancellationToken));
        var compared = await CompareStoresAsync(Live, Staging, PlatformMigrationLayout.SplitStoreFor, cancellationToken);
        var (comparisons, compareFailure) = Split(compared);
        if (compareFailure is not null)
        {
            return new MigrationFailed("verify", compareFailure);
        }

        checks.AddRange(AccountChecks(comparisons));
        checks.Add(await OwnershipCheckAsync(Staging, legacy, cancellationToken));
        var after = await LastSeqAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken);
        checks.Add(after switch
        {
            long seq when seq == sourceSeq => Pass("source_stable", $"the source stayed at seq {Count(seq)} during verification"),
            long seq => Fail("source_stable", $"the source moved from seq {Count(sourceSeq)} to {Count(seq)} during verification; fence and stop the server"),
            StepFailure failure => Fail("source_stable", failure.Detail),
        });

        var passed = checks.All(static check => check.Passed) && comparisons.All(static comparison => comparison.Matches);
        var digest = CombinedDigest(comparisons);
        var next = passed
            ? current with
            {
                Phase = MigrationPhase.Verified,
                Verified = new VerifyRecord(sourceSeq, fenced, _time.GetUtcNow(), digest, comparisons.Sum(static comparison => comparison.TargetDocuments)),
            }
            : current with { Phase = MigrationPhase.Backfilled, Verified = null };
        return Commit(
            "verify",
            next,
            passed ? $"Verified at source seq {sourceSeq}, digest {digest}." : "Verification failed closed.",
            checks,
            comparisons: comparisons);
    }

    private static IEnumerable<MigrationCheck> AccountChecks(IReadOnlyList<CollectionComparison> comparisons) =>
        AccountCollections
            .Select(name => comparisons.FirstOrDefault(comparison => string.Equals(comparison.Collection, name, StringComparison.Ordinal)))
            .OfType<CollectionComparison>()
            .Select(static comparison => comparison.Matches
                ? Pass($"preserved:{comparison.Collection}", $"{Count(comparison.TargetDocuments)} documents identical in {comparison.TargetDb}")
                : Fail($"preserved:{comparison.Collection}", $"{Count(comparison.SourceDocuments)} source vs {Count(comparison.TargetDocuments)} target documents"));

    private async ValueTask<MigrationCheck> OwnershipCheckAsync(DocumentEngine split, IReadOnlyList<CollectionDefinition> legacy, CancellationToken cancellationToken)
    {
        var references = OwnershipReferences(legacy, PlatformMigrationLayout.SplitCrossStoreReferences(legacy));
        var idCache = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var reference in references)
        {
            var orphans = await OrphansAsync(
                split,
                reference.SourceDb,
                reference.Collection,
                reference.Field,
                split,
                reference.TargetDb,
                reference.TargetCollection,
                idCache,
                cancellationToken);
            var problem = orphans switch
            {
                0L => null,
                long count => $"{reference.Collection}.{reference.Field} has {Count(count)} values missing from {reference.TargetDb}.{reference.TargetCollection}",
                StepFailure failure => failure.Detail,
            };
            if (problem is not null)
            {
                problems.Add(problem);
            }
        }

        return problems.Count == 0
            ? Pass("ownership", $"{Count(references.Count)} cross-store references resolve to existing documents")
            : Fail("ownership", string.Join("; ", problems));
    }

    private static async ValueTask<MigrationCheck> SplitSchemaCheckAsync(
        IReadOnlyList<CollectionDefinition> legacy,
        DocumentEngine split,
        CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        var expectedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var databaseKey in (string[])[PlatformMigrationLayout.AuthDb, PlatformMigrationLayout.SystemDb])
        {
            var listed = await ListCollectionsAsync(split, databaseKey, cancellationToken);
            var (actual, failure) = Split(listed);
            if (failure is not null)
            {
                return Fail("split_schema", failure);
            }

            var actualByName = actual.ToDictionary(static collection => collection.Name, StringComparer.Ordinal);
            foreach (var collection in legacy.Where(collection => string.Equals(PlatformMigrationLayout.SplitStoreFor(collection.Name), databaseKey, StringComparison.Ordinal)))
            {
                expectedNames.Add($"{databaseKey}/{collection.Name}");
                var expected = PlatformMigrationLayout.ToSplitDefinition(collection);
                if (!actualByName.TryGetValue(collection.Name, out var found))
                {
                    problems.Add($"{databaseKey}.{collection.Name} is missing");
                }
                else if (!string.Equals(Signature(expected.Mode, expected.Fields ?? [], expected.Indexes ?? [], expected.Relations ?? []),
                    Signature(found.Mode, found.Fields, found.Indexes, found.Relations), StringComparison.Ordinal))
                {
                    problems.Add($"{databaseKey}.{collection.Name} differs from the converted source schema");
                }
            }

            problems.AddRange(actual
                .Where(collection => !expectedNames.Contains($"{databaseKey}/{collection.Name}"))
                .Select(collection => $"{databaseKey}.{collection.Name} has no source collection"));
        }

        return problems.Count == 0
            ? Pass("split_schema", $"{Count(legacy.Count)} collections match the converted source schema")
            : Fail("split_schema", string.Join("; ", problems));
    }

    private static string Signature(
        CollectionMode mode,
        IReadOnlyList<FieldDefinition> fields,
        IReadOnlyList<IndexDefinition> indexes,
        IReadOnlyList<RelationDefinition> relations) =>
        string.Join(
            "|",
            [
                mode.ToString(),
                .. fields.OrderBy(static field => field.Name, StringComparer.Ordinal).Select(static field => string.Join(
                    ",",
                    field.Name,
                    field.Type.ToString(),
                    field.Required.ToString(CultureInfo.InvariantCulture),
                    field.Unique.ToString(CultureInfo.InvariantCulture),
                    field.RefCollection ?? string.Empty,
                    field.Type == FieldType.Ref ? field.OnDelete.ToString() : string.Empty,
                    field.DefaultValue ?? string.Empty,
                    field.Searchable.ToString(CultureInfo.InvariantCulture),
                    string.Join(";", field.AllowedValues ?? []))),
                .. indexes.OrderBy(static index => index.Name, StringComparer.Ordinal)
                    .Select(static index => $"i:{index.Name}:{string.Join(";", index.Fields)}:{index.Unique.ToString(CultureInfo.InvariantCulture)}"),
                .. relations.OrderBy(static relation => relation.Name, StringComparer.Ordinal)
                    .Select(static relation => $"r:{relation.Name}:{relation.TargetCollection}:{relation.LocalField}:{relation.TargetField}:{relation.Many.ToString(CultureInfo.InvariantCulture)}"),
            ]);
}
