namespace TerraScale.Dashboard.Pages.Setup.ViewModels;

internal static class SetupGate
{
    private static readonly SemaphoreSlim[] Stripes = [.. Enumerable.Range(0, 64).Select(static _ => new SemaphoreSlim(1, 1))];

    public static async ValueTask<Lease> EnterAsync(string userId, CancellationToken cancellationToken)
    {
        var stripe = Stripes[(uint)StringComparer.Ordinal.GetHashCode(userId) % (uint)Stripes.Length];
        await stripe.WaitAsync(cancellationToken);
        return new Lease(stripe);
    }

    internal readonly struct Lease(SemaphoreSlim stripe) : IDisposable
    {
        public void Dispose() => stripe.Release();
    }
}
