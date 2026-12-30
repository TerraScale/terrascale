using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Identity;

public sealed partial class AppTenants
{
    private readonly record struct MemberKey(string AppId, string UserId, string TenantId);
    private readonly Dictionary<MemberKey, (bool Allowed, long Expires)> _members = new();
    private long _membershipEpoch;
    private (long Tenant, long Member) _membersVersion;

    public async ValueTask<bool> IsMemberAsync(AppKey key, string userId, string tenantId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(tenantId))
        {
            return false;
        }

        var member = new MemberKey(key.Id, userId, tenantId);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            (long Tenant, long Member) version;
            lock (_lock)
            {
                version = (Volatile.Read(ref _epoch), Volatile.Read(ref _membershipEpoch));
                if (_membersVersion != version)
                {
                    _members.Clear();
                    _membersVersion = version;
                }

                if (_members.TryGetValue(member, out var cached) && cached.Expires > _time.GetTimestamp())
                {
                    return cached.Allowed;
                }
            }

            var allowed = await CheckMemberAsync(key, userId, tenantId, cancellationToken);
            lock (_lock)
            {
                if (version != (Volatile.Read(ref _epoch), Volatile.Read(ref _membershipEpoch)))
                {
                    if (attempt == 2)
                    {
                        return allowed;
                    }

                    continue;
                }

                if (_members.Count >= MaxCachedEntries)
                {
                    _members.Clear();
                }

                var lifetime = allowed ? PositiveLifetime : NegativeLifetime;
                _members[member] = (allowed, _time.GetTimestamp() + (long)(lifetime.TotalSeconds * _time.TimestampFrequency));
                return allowed;
            }
        }

        return false;
    }

    private async ValueTask<bool> CheckMemberAsync(AppKey key, string userId, string tenantId, CancellationToken cancellationToken)
    {
        if (await FromIdAsync(key.ProjectId, tenantId, cancellationToken) is not AppTenant tenant)
        {
            return false;
        }

        if (tenant.ExternalId == TenantIdentity.PersonalExternalId(key.Id, userId)
            && await _engine.GetDocumentAsync(SystemStore.SystemDb, SystemStore.TenantsCol, tenantId, cancellationToken: cancellationToken) is StoredDocument personal
            && SystemDocuments.ReadString(personal, "type") == TenancyRules.PersonType)
        {
            return true;
        }

        var filter = new FilterNode(FilterOperator.And, Children: [Eq("app_id", key.Id), Eq("user_id", userId)]);
        return await _engine.QueryAsync(_hostingDatabaseKey, HostingSchema.Users,
            new QueryRequest(Where: filter, Limit: 2, IncludeTotal: false), cancellationToken) is QueryResponse { Items: [var account] }
            && SystemDocuments.ReadString(account, "project_id") == key.ProjectId
            && SystemDocuments.ReadString(account, "tenant_id") == tenantId;
    }
}
