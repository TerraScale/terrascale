namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private static readonly TimeSpan CopyWait = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan CopyPoll = TimeSpan.FromMilliseconds(20);

    private static bool IsAlone(StrongOwner? entry) => entry is { Backup: null, Former: null };

    private static bool NeedsToStandAlone(StrongAppendOutcome outcome) => outcome switch
    {
        StrongAppendAccepted => false,
        StrongAppendUnknown or StrongAppendUnsent => true,
        StrongAppendRejected rejected => rejected.Reason is not (StrongReasons.Sealed or StrongReasons.Behind),
    };

    private async ValueTask WaitForCopyAsync(StrongDatabase state, CancellationToken cancellationToken)
    {
        while (state.Serving && Volatile.Read(ref state.SeeksCopy) && _time.GetElapsedTime(state.SeeksSince) < CopyWait)
        {
            Kick(state);
            await Task.Delay(CopyPoll, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> HasCopyOrStandsAloneAsync(StrongDatabase state)
    {
        if (state.Entry is not { } entry)
        {
            return false;
        }

        if (entry.Backup is { } backup && _discovery.Find(backup) is not null
            && (!state.BackupSuspect || (!state.BackupLost && await RenewAsync(state, _stop.Token).ConfigureAwait(false))))
        {
            return true;
        }

        return await StandAloneAsync(state).ConfigureAwait(false);
    }

    private async ValueTask<bool> StandAloneAsync(StrongDatabase state)
    {
        await state.Transition.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (_owners is null || !state.Serving || state.Entry is not { } current)
                {
                    return false;
                }

                if (IsAlone(current))
                {
                    return true;
                }

                var next = current with { Term = NextTerm(state, current, state.Log), Backup = null, Former = null, FormerTerm = 0, FormerNeeds = null };
                state.TriedTerm = next.Term;
                await WriteLogAsync(state, log => log.Propose(next)).ConfigureAwait(false);
                var written = await _owners.SwapAsync(state.Key, next, state.Revision, CancellationToken.None).ConfigureAwait(false);
                if (written.Seen is not { } found)
                {
                    StepDown(state, "the ownership store did not say whether this server continues alone");
                    return false;
                }

                state.Revision = found.Revision;
                if (IsMine(found.Entry) && IsAlone(found.Entry))
                {
                    await WriteLogAsync(state, log => log.Confirm(found.Entry)).ConfigureAwait(false);
                    NoteAlone(state, found.Entry);
                    return true;
                }

                if (found.Entry != current)
                {
                    StepDown(state, $"{found.Entry.Owner} owns term {found.Entry.Term}");
                    state.Entry = found.Entry;
                    return false;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StepDown(state, "the local strong log cannot be written");
            LogStoreFault(_logger, "continue alone", ex.Message);
            return false;
        }
        finally
        {
            state.Transition.Release();
        }
    }

    private void NoteAlone(StrongDatabase state, StrongOwner entry)
    {
        state.Entry = entry;
        state.Served = entry;
        state.Adoption = null;
        state.Leased = false;
        state.BackupLost = false;
        state.BackupSuspect = false;
        state.BackupDownSince = 0;
        state.BehindSince = 0;
        LogAlone(_logger, state.EngineKey, state.Mode, entry.Term);
    }

    [LoggerMessage(7670, LogLevel.Warning, "Database {DatabaseKey} ({Mode}) continues on this server alone at term {Term}; the next server that catches up becomes its second copy")]
    private static partial void LogAlone(ILogger logger, string databaseKey, string mode, long term);
}
