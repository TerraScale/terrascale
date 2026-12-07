namespace TerraScale.Sdk;

public readonly record struct TokenRequest(bool Refresh);

public delegate ValueTask<string?> TerraScaleTokenProvider(TokenRequest request, CancellationToken cancellationToken);

internal readonly record struct SdkBearer(string? Token, bool Provided);

internal readonly union SdkBearerOutcome(SdkBearer, TransportFailure);

internal sealed class SdkTokenSource(TerraScaleTokenProvider provider)
{
    private readonly Lock _gate = new();
    private Task<SdkBearerOutcome>? _refreshing;
    private string? _last;

    public async ValueTask<SdkBearerOutcome> GetAsync(CancellationToken cancellationToken)
    {
        Task<SdkBearerOutcome>? refreshing;
        lock (_gate)
        {
            refreshing = _refreshing;
        }
        if (refreshing is not null)
        {
            return await refreshing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        return await CallAsync(new TokenRequest(Refresh: false), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<string?> RenewAsync(string? rejected, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _last) is { } latest && !string.Equals(latest, rejected, StringComparison.Ordinal))
        {
            return latest;
        }
        TaskCompletionSource<SdkBearerOutcome>? owner = null;
        Task<SdkBearerOutcome> pending;
        lock (_gate)
        {
            if (_refreshing is null)
            {
                owner = new TaskCompletionSource<SdkBearerOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                _refreshing = owner.Task;
            }
            pending = _refreshing;
        }
        if (owner is not null)
        {
            _ = RefreshAsync(owner);
        }
        var renewed = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        return renewed switch
        {
            SdkBearer { Token: { } token } when !string.Equals(token, rejected, StringComparison.Ordinal) => token,
            SdkBearer => null,
            TransportFailure => null,
        };
    }

    private async Task RefreshAsync(TaskCompletionSource<SdkBearerOutcome> owner)
    {
        var result = await CallAsync(new TokenRequest(Refresh: true), CancellationToken.None).ConfigureAwait(false);
        lock (_gate)
        {
            _refreshing = null;
        }
        owner.SetResult(result);
    }

    private async ValueTask<SdkBearerOutcome> CallAsync(TokenRequest request, CancellationToken cancellationToken)
    {
        string? token;
        try
        {
            token = await provider(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new TransportFailure($"The token provider failed: {ex.GetType().Name}: {ex.Message}") { Code = ApiErrorCodes.TokenUnavailable };
        }
        var value = string.IsNullOrEmpty(token) ? null : token;
        Volatile.Write(ref _last, value);
        return new SdkBearer(value, Provided: true);
    }
}
