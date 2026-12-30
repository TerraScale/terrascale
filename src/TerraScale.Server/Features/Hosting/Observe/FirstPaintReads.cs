using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Hosting.Observe;

internal sealed class FirstPaintReads(DashboardOptions console, TimeProvider clock)
{
    private const int MaxPainted = 512;

    private readonly record struct Read(object Outcome, bool Keep);

    private readonly FirstPaintCache<string, Read> _painted = new(clock, MaxPainted, static read => read.Keep);

    public async ValueTask<TOutcome> ReadAsync<TOutcome>(
        HttpContext context,
        Func<bool, CancellationToken, ValueTask<TOutcome>> read,
        Func<TOutcome, bool> keep,
        CancellationToken cancellationToken)
        where TOutcome : notnull
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(keep);
        var key = context.Request.Path.Value + context.Request.QueryString.Value;
        if (console.IsFirstPaint(context))
        {
            var (painted, refresh) = await _painted.PaintAsync(key, token => RunAsync(true, token), token => RunAsync(false, token), cancellationToken).ConfigureAwait(false);
            FirstPaint.Report(context, refresh);
            return (TOutcome)painted.Outcome;
        }

        var outcome = await read(true, cancellationToken).ConfigureAwait(false);
        _painted.Remember(key, new Read(outcome, keep(outcome)));
        return outcome;

        async ValueTask<Read> RunAsync(bool askPeers, CancellationToken token)
        {
            var value = await read(askPeers, token).ConfigureAwait(false);
            return new Read(value, keep(value));
        }
    }
}
