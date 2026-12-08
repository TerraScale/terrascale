using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Infrastructure;

public readonly record struct GuessGuardLoad(int Tracked, int Capacity);

public sealed partial class AuthFailures
{
    public const int GuessCapacity = 100_000;

    public static readonly TimeSpan UnrecordedRetryAfter = TimeSpan.FromSeconds(5);

    private const string ShadowPrefix = "guess_";

    private const int GuessSweepBatch = 32;

    private readonly Lock _guessLock = new();

    private readonly Dictionary<UInt128, Guess> _guesses = [];

    private readonly SortedSet<GuessSlot> _guessOrder = [];

    private readonly LinkedList<Guess> _guessRecency = [];

    private int _unrecorded;

    private sealed class Guess
    {
        public Guess(UInt128 key)
        {
            Key = key;
            Recent = new LinkedListNode<Guess>(this);
        }

        public UInt128 Key { get; }

        public LinkedListNode<Guess> Recent { get; }

        public long[] Failures { get; set; } = [];

        public long UntilMs { get; set; }

        public GuessSlot Slot => new(UntilMs, Failures.Length, Failures.Length == 0 ? 0L : Failures[^1], Key);
    }

    private readonly record struct GuessSlot(long UntilMs, int Count, long LastMs, UInt128 Key) : IComparable<GuessSlot>
    {
        public int CompareTo(GuessSlot other)
        {
            var order = UntilMs.CompareTo(other.UntilMs);
            order = order != 0 ? order : Count.CompareTo(other.Count);
            order = order != 0 ? order : LastMs.CompareTo(other.LastMs);
            return order != 0 ? order : Key.CompareTo(other.Key);
        }
    }

    public GuessGuardLoad GuessLoad
    {
        get
        {
            lock (_guessLock)
            {
                return new GuessGuardLoad(_guesses.Count, GuessCapacity);
            }
        }
    }

    public ValueTask<FailureTurnOutcome> EnterLoginAsync(string userId, string email, CancellationToken cancellationToken) =>
        EnterCoreAsync(userId, FailureScope.Login, email, cancellationToken);

    public ValueTask<FailureTurnOutcome> EnterUnknownLoginAsync(string email, CancellationToken cancellationToken) =>
        EnterCoreAsync(ShadowId(email), FailureScope.Login, email, cancellationToken);

    public bool Unrecorded => Volatile.Read(ref _unrecorded) == 1;

    public FailureState RecordUnrecorded(string email)
    {
        Interlocked.Exchange(ref _unrecorded, 1);
        return RecordGuess(email);
    }

    public bool GuessesPending(string email)
    {
        if (Unrecorded)
        {
            return true;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_guessLock)
        {
            return _guesses.TryGetValue(KeyOf(email), out var guess) && LiveCount(guess.Failures, now) > 0;
        }
    }

    public void ForgetGuesses(string email)
    {
        lock (_guessLock)
        {
            if (_guesses.TryGetValue(KeyOf(email), out var guess))
            {
                DropGuess(guess);
            }
        }
    }

    internal static long? LockedUntilMs(ReadOnlySpan<long> sortedWallMs)
    {
        long? until = null;
        for (var rank = Threshold; rank <= sortedWallMs.Length; rank++)
        {
            var end = sortedWallMs[rank - 1] + (long)LockoutDelay(rank).TotalMilliseconds;
            until = until is { } latest && latest >= end ? latest : end;
        }

        return until;
    }

    internal async ValueTask<FailureStateOutcome> RecordGuessInTurnAsync(string shadowId, string email, CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(shadowId, cancellationToken);
        return rows switch
        {
            IReadOnlyList<Row> => RecordGuess(email),
            SystemStorageError failure => failure,
        };
    }

    private DateTimeOffset? GuessLockedUntil(string? email)
    {
        if (email is null)
        {
            return null;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_guessLock)
        {
            return _guesses.TryGetValue(KeyOf(email), out var guess) && guess.UntilMs > now
                ? DateTimeOffset.FromUnixTimeMilliseconds(guess.UntilMs)
                : null;
        }
    }

    private FailureState RecordGuess(string email)
    {
        var key = KeyOf(email);
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_guessLock)
        {
            SweepGuesses(now);
            if (!_guesses.TryGetValue(key, out var guess))
            {
                EvictGuessForRoom();
                guess = new Guess(key);
                _guesses[key] = guess;
            }
            else if (guess.UntilMs > now)
            {
                return new FailureState(guess.Failures.Length, DateTimeOffset.FromUnixTimeMilliseconds(guess.UntilMs));
            }
            else
            {
                _guessOrder.Remove(guess.Slot);
                _guessRecency.Remove(guess.Recent);
            }

            var oldest = now - (long)Memory.TotalMilliseconds;
            guess.Failures = [.. guess.Failures.Where(at => at > oldest).Append(now).TakeLast(RecordedPerNode)];
            guess.UntilMs = LockedUntilMs(guess.Failures) ?? 0L;
            _guessOrder.Add(guess.Slot);
            _guessRecency.AddLast(guess.Recent);
            return new FailureState(guess.Failures.Length, guess.UntilMs > now ? DateTimeOffset.FromUnixTimeMilliseconds(guess.UntilMs) : null);
        }
    }

    private void EvictGuessForRoom()
    {
        if (_guesses.Count < GuessCapacity)
        {
            return;
        }

        DropGuess(_guesses[_guessOrder.Min.Key]);
    }

    private void SweepGuesses(long now)
    {
        var oldest = now - (long)Memory.TotalMilliseconds;
        for (var swept = 0; swept < GuessSweepBatch && _guessRecency.First is { } stale && stale.Value.Failures[^1] <= oldest; swept++)
        {
            DropGuess(stale.Value);
        }
    }

    private void DropGuess(Guess guess)
    {
        _guessOrder.Remove(guess.Slot);
        _guessRecency.Remove(guess.Recent);
        _guesses.Remove(guess.Key);
    }

    private void MarkRecorded(bool recorded) => Interlocked.Exchange(ref _unrecorded, recorded ? 0 : 1);

    private static int LiveCount(long[] failures, long now)
    {
        var oldest = now - (long)Memory.TotalMilliseconds;
        return failures.Count(at => at > oldest);
    }

    private static UInt128 KeyOf(string email)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(email), digest);
        return BinaryPrimitives.ReadUInt128BigEndian(digest);
    }

    private static string ShadowId(string email) => ShadowPrefix + KeyOf(email).ToString("x32", CultureInfo.InvariantCulture);
}
