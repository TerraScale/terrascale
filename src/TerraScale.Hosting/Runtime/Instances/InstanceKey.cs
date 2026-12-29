namespace TerraScale.Hosting;

internal readonly struct AffinityLaneKey(string? tenantId, string subKey) : IEquatable<AffinityLaneKey>
{
    public string? TenantId { get; } = tenantId;

    public string SubKey { get; } = subKey;

    public bool Equals(AffinityLaneKey other) =>
        string.Equals(TenantId, other.TenantId, StringComparison.Ordinal)
        && string.Equals(SubKey, other.SubKey, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is AffinityLaneKey other && Equals(other);

    public override int GetHashCode()
    {
        var h1 = TenantId is null ? 0 : StringComparer.Ordinal.GetHashCode(TenantId);
        var h2 = StringComparer.Ordinal.GetHashCode(SubKey);
        return HashCode.Combine(h1, h2);
    }
}

internal readonly record struct ResolvedInstanceKey(
    bool UseFresh,
    bool IsKeyedLane,
    string? TenantId,
    string? SubKey,
    string? GuestKey)
{
    public AffinityLaneKey ToLaneKey() => new(TenantId, SubKey!);

    public static ResolvedInstanceKey Resolve(
        AppInstanceConfig config,
        bool tenancyRequired,
        AppInvocation invocation,
        string? room)
    {
        if (config.Mode != AppInstances.LongLived)
        {
            return new ResolvedInstanceKey(true, false, null, null, null);
        }

        var tenantId = string.IsNullOrEmpty(invocation.Tenant?.Id) ? null : invocation.Tenant.Id;
        if (tenancyRequired && tenantId is null)
        {
            return new ResolvedInstanceKey(true, false, null, null, null);
        }

        switch (config.Key)
        {
            case AppInstanceKeyMode.None:
                return new ResolvedInstanceKey(
                    UseFresh: false,
                    IsKeyedLane: false,
                    TenantId: tenantId,
                    SubKey: null,
                    GuestKey: tenancyRequired ? tenantId : null);

            case AppInstanceKeyMode.Tenant:
                if (tenantId is null)
                {
                    return new ResolvedInstanceKey(true, false, null, null, null);
                }

                return new ResolvedInstanceKey(
                    UseFresh: false,
                    IsKeyedLane: true,
                    TenantId: tenantId,
                    SubKey: tenantId,
                    GuestKey: tenantId);

            case AppInstanceKeyMode.User:
                var userId = string.IsNullOrEmpty(invocation.User?.Id) ? null : invocation.User.Id;
                if (userId is null)
                {
                    return new ResolvedInstanceKey(true, false, null, null, null);
                }

                return new ResolvedInstanceKey(
                    UseFresh: false,
                    IsKeyedLane: true,
                    TenantId: tenantId,
                    SubKey: userId,
                    GuestKey: userId);

            case AppInstanceKeyMode.Room:
                var roomKey = string.IsNullOrEmpty(room) ? null : room;
                if (roomKey is null)
                {
                    return new ResolvedInstanceKey(true, false, null, null, null);
                }

                return new ResolvedInstanceKey(
                    UseFresh: false,
                    IsKeyedLane: true,
                    TenantId: tenantId,
                    SubKey: roomKey,
                    GuestKey: roomKey);

            default:
                return new ResolvedInstanceKey(true, false, null, null, null);
        }
    }
}
