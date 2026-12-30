using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Features.UserPools;

public sealed partial class UserPools
{
    public const int MaxPasskeyDomains = 1000;

    private static readonly PoolError DomainMissing = new(
        404, "passkey_domain_not_found", "This user pool has no passkey domain with this rpId. Add it under /passkey-domains first.");

    public async ValueTask<PoolResult<PoolPasskeyDomainList>> ListPasskeyDomainsAsync(PoolContext pool, int limit, string? cursor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (limit is < 1 or > MaxPage)
        {
            return Invalid($"limit must be from 1 to {MaxPage}.");
        }

        return await _storage.QueryAsync(
            pool.Key, PoolSchema.PasskeyDomains, new QueryRequest(Sort: [new SortSpec("rp_id")], Limit: limit, Cursor: cursor, IncludeTotal: false), cancellationToken) switch
        {
            QueryResponse page => new PoolPasskeyDomainList([.. page.Items.Select(ToDomain)], page.NextCursor),
            PoolError error => error,
        };
    }

    public ValueTask<PoolResult<PoolPasskeySettings>> SavePasskeyDomainAsync(PoolContext pool, string rpId, PoolPasskeyDomainRequest request, CancellationToken cancellationToken) =>
        RetryAsync<PoolPasskeySettings>(async () =>
        {
            ArgumentNullException.ThrowIfNull(request);
            var domain = new PoolPasskeySettings(rpId, request.RpName, request.Origins);
            if (!PoolRules.IsPasskeySetup(domain))
            {
                return Invalid("A passkey domain needs " + PoolRules.PasskeySetupRule);
            }

            var loaded = await LoadAsync(pool, cancellationToken);
            if (loaded is not PoolState state)
            {
                return Fail(loaded);
            }

            if (state.Settings.Passkeys?.RpId == rpId)
            {
                return new PoolError(409, "main_passkey_domain", "This is the passkey domain in the settings of the user pool. Change its origins there.");
            }

            var writes = new PoolWrites();
            var data = new Dictionary<string, object?>(StringComparer.Ordinal) { ["rp_id"] = rpId, ["rp_name"] = domain.RpName, ["origins"] = domain.Origins };
            using var gate = await _gates.AcquireAsync("passkey-domains:" + pool.Key, cancellationToken);
            switch (await _storage.FindAsync(pool.Key, PoolSchema.PasskeyDomains, cancellationToken, ("rp_id", rpId)))
            {
                case PoolError error:
                    return error;
                case StoredDocument existing:
                    writes.Update(PoolSchema.PasskeyDomains, existing, data);
                    break;
                case PoolMissing:
                    var counted = await _storage.QueryAsync(pool.Key, PoolSchema.PasskeyDomains, new QueryRequest(Limit: 1, IncludeTotal: true), cancellationToken);
                    if (counted is not QueryResponse page)
                    {
                        return Fail(counted);
                    }

                    if (page.Total >= MaxPasskeyDomains)
                    {
                        return new PoolError(409, "too_many_passkey_domains", $"A user pool has at most {MaxPasskeyDomains} passkey domains.");
                    }

                    writes.Create(PoolSchema.PasskeyDomains, null, data);
                    break;
            }

            Record(writes, "pool.passkey_domain_saved", detail: rpId);
            return await _storage.CommitAsync(pool.Key, writes) switch
            {
                PoolDone => domain,
                PoolError { Code: PoolStorage.DuplicateCode } => PoolStorage.Conflict,
                PoolError error => error,
            };
        });

    public ValueTask<PoolResult<PoolDone>> DeletePasskeyDomainAsync(PoolContext pool, string rpId, CancellationToken cancellationToken) =>
        RetryAsync<PoolDone>(async () =>
        {
            var found = await _storage.FindAsync(pool.Key, PoolSchema.PasskeyDomains, cancellationToken, ("rp_id", rpId));
            if (found is not StoredDocument existing)
            {
                return Fail(found, DomainMissing);
            }

            var writes = new PoolWrites().Delete(PoolSchema.PasskeyDomains, existing);
            Record(writes, "pool.passkey_domain_removed", detail: rpId);
            return await _storage.CommitAsync(pool.Key, writes);
        });

    private async ValueTask<PoolResult<PoolPasskeySettings>> PasskeySetupAsync(PoolState state, string? rpId, CancellationToken cancellationToken)
    {
        var main = state.Settings.Passkeys;
        if (rpId is null || rpId == main?.RpId)
        {
            return main is null ? PasskeysOff : main;
        }

        return await _storage.FindAsync(state.Pool.Key, PoolSchema.PasskeyDomains, cancellationToken, ("rp_id", rpId)) switch
        {
            StoredDocument domain => ToDomain(domain),
            PoolMissing => DomainMissing,
            PoolError error => error,
        };
    }

    private static PoolPasskeySettings ToDomain(StoredDocument domain) =>
        new(domain.Text("rp_id") ?? string.Empty, domain.Text("rp_name") ?? string.Empty, domain.Read<string[]>("origins") ?? []);
}
