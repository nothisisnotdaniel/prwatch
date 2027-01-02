using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>The random values of the handshake; fixed ones in the tests.</summary>
internal sealed record RemoteRandom
{
    /// <summary>From .NET's secure random source.</summary>
    public static readonly RemoteRandom Secure = new()
    {
        Challenge = () => RandomNumberGenerator.GetBytes(RemoteProtocol.ChallengeBytes),
        Code = () => RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture),
    };

    public required Func<byte[]> Challenge { get; init; }

    /// <summary>Gives 8 digits.</summary>
    public required Func<string> Code { get; init; }
}

/// <summary>One pairing, from its code to its end.</summary>
internal sealed class Pairing
{
    public Pairing(KnownWorker worker, string code, bool needsConfirm, string source, DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(source);
        Worker = worker;
        Code = code;
        NeedsConfirm = needsConfirm;
        Source = source;
        AnswerBy = startedAt + Pairings.AnswerTime;
        EndsAt = startedAt + Pairings.Lifetime;
    }

    public KnownWorker Worker { get; }

    /// <summary>The device that started it (<see cref="RemoteSource"/>).</summary>
    public string Source { get; }

    public string Code { get; }

    /// <summary>A worker that is paired already must confirm this one.</summary>
    public bool NeedsConfirm { get; }

    /// <summary>Without the waiting worker's answer by then, the code runs out.</summary>
    public DateTimeOffset AnswerBy { get; }

    /// <summary>The code runs out then, answered or not.</summary>
    public DateTimeOffset EndsAt { get; }

    /// <summary>Completes when the pairing ends: with <c>null</c> when the worker is paired, else with one of
    /// <see cref="RemoteErrors"/>.</summary>
    public Task<string?> Ended => ended.Task;

    internal bool Answered { get; set; }

    internal bool Confirmed { get; set; }

    private readonly TaskCompletionSource<string?> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void End(string? error)
    {
        ended.TrySetResult(error);
    }

    /// <summary>True when the code has run out at <paramref name="now"/>.</summary>
    internal bool IsOver(DateTimeOffset now)
    {
        return now >= EndsAt || (!Answered && now >= AnswerBy);
    }
}

/// <summary>The one pairing that may run at a time, in memory only. Its code counts once, for <see cref="AnswerTime"/>
/// until the waiting worker answers and for <see cref="Lifetime"/> in total. While no worker is known, the waiting
/// worker's own user completes it; after that also a paired worker must confirm it. A worker that is paired already may
/// pair again, for a new name, without another one. A device (<see cref="RemoteSource"/>) whose code ran out or was
/// refused on a paired machine can't start a pairing for <see cref="RefusedLockout"/>, one that ended its own for
/// longer with each of its own cancels (<see cref="OwnCancelLockout"/>). Its lock also guards the list of paired
/// workers: who gets a place (<see cref="Admit"/>) and who is removed (<see cref="Remove"/>).</summary>
internal sealed class Pairings
{
    /// <summary>A code without the waiting worker's answer runs out after this.</summary>
    public static readonly TimeSpan AnswerTime = TimeSpan.FromMinutes(3);

    /// <summary>Every code runs out after this, from its start.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>How long a device whose code ran out, or was refused on a paired machine, can't start a
    /// pairing.</summary>
    public static readonly TimeSpan RefusedLockout = TimeSpan.FromHours(1);

    /// <summary>How long a device that ended its own pairing for the first time can't start the next one.</summary>
    public static readonly TimeSpan OwnEndLockout = TimeSpan.FromMinutes(1);

    /// <summary>The longest wait after an own cancel.</summary>
    public static readonly TimeSpan LongestOwnEndLockout = TimeSpan.FromHours(24);

    /// <summary>A device's count of own cancels is forgotten this long after its last one.</summary>
    public static readonly TimeSpan OwnCancelMemory = TimeSpan.FromDays(7);

    /// <summary>The most devices that are kept locked out; past it the expired ones go first, then the one that ends
    /// soonest.</summary>
    public const int MaxLockouts = 256;

    /// <summary>The most devices whose own cancels are counted; past it the forgotten counts go first, then the one
    /// whose last own cancel is oldest.</summary>
    public const int MaxCancelCounts = 256;

    /// <summary>With this many paired workers a new one is refused. A longer list, from before this limit, still
    /// counts.</summary>
    public const int MaxPaired = 20;

    private readonly object gate = new();

    private readonly IKnownWorkers known;

    private readonly RemoteRandom random;

    private readonly TimeProvider time;

    private Pairing? current;

    /// <summary>The devices that can't start a pairing, each until its time; in memory only.</summary>
    private readonly Dictionary<string, DateTimeOffset> lockouts = new(StringComparer.Ordinal);

    /// <summary>The own cancels of each device, with the time of its last one; in memory only.</summary>
    private readonly Dictionary<string, OwnCancels> cancels = new(StringComparer.Ordinal);

    /// <summary>The list as it was last read or saved.</summary>
    private ImmutableArray<KnownWorker> lastKnown = [];

    public Pairings(IKnownWorkers known, RemoteRandom random, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(known);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(time);
        this.known = known;
        this.random = random;
        this.time = time;
    }

    /// <summary>The paired workers. While the list can't be read it is the last one that could, so that a machine that is
    /// connected stays in reach.</summary>
    public ImmutableArray<KnownWorker> Known
    {
        get
        {
            lock (gate)
            {
                _ = Read();
                return lastKnown;
            }
        }
    }

    /// <summary>The running pairing, or <c>null</c>.</summary>
    public Pairing? Current
    {
        get
        {
            lock (gate)
            {
                if (current is not null && current.IsOver(time.GetUtcNow()))
                {
                    EndCurrent(RemoteErrors.CodeExpired, RefusedLockout);
                }

                return current;
            }
        }
    }

    /// <summary>The number of devices whose own cancels are counted, forgotten ones included.</summary>
    public int CancelCountDevices
    {
        get
        {
            lock (gate)
            {
                return cancels.Count;
            }
        }
    }

    /// <summary>The number of devices that are kept locked out, expired ones included.</summary>
    public int LockoutCount
    {
        get
        {
            lock (gate)
            {
                return lockouts.Count;
            }
        }
    }

    /// <summary>Starts a pairing for <paramref name="worker"/> from the <see cref="RemoteSource.None"/> device, or
    /// gives <c>null</c> with the reason.</summary>
    public Pairing? Start(KnownWorker worker, out string error)
    {
        return Start(worker, RemoteSource.None, out error);
    }

    /// <summary>Starts a pairing for <paramref name="worker"/> from the device <paramref name="source"/>, or gives
    /// <c>null</c> with the reason. A device that is locked out gets <see cref="RemoteErrors.PairingBusy"/>.</summary>
    public Pairing? Start(KnownWorker worker, string source, out string error)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(source);
        lock (gate)
        {
            error = RemoteErrors.WorkersUnknown;
            if (Read() is not { } workers)
            {
                return null;
            }

            if (Current is not null || IsLockedOut(source))
            {
                error = RemoteErrors.PairingBusy;
                return null;
            }

            if (Refusal(workers, worker) is { } refusal)
            {
                error = refusal;
                return null;
            }

            error = "";
            current = new Pairing(worker, random.Code(), NeedsConfirm(workers, worker), source, time.GetUtcNow());
            return current;
        }
    }

    /// <summary>The waiting worker's user answered. The pairing's <see cref="Pairing.Ended"/> says what became of
    /// it.</summary>
    public void Answer(Pairing pairing, RemoteReply reply)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        ArgumentNullException.ThrowIfNull(reply);
        lock (gate)
        {
            if (Current != pairing)
            {
                return;
            }

            if (!reply.Yes || reply.Code != pairing.Code)
            {
                CancelCurrent();
                return;
            }

            pairing.Answered = true;
            CompleteWhenReady(pairing);
        }
    }

    /// <summary>The user of the paired worker with the key <paramref name="confirmer"/> answered for the shown
    /// <paramref name="pairing"/>. Gives <c>null</c> when a yes counted, else one of <see cref="RemoteErrors"/>.</summary>
    public string? Confirm(Pairing pairing, string confirmer, RemoteReply reply)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        ArgumentNullException.ThrowIfNull(confirmer);
        ArgumentNullException.ThrowIfNull(reply);
        lock (gate)
        {
            if (Current != pairing || reply.Code != pairing.Code)
            {
                return RemoteErrors.CodeEnded;
            }

            if (Read() is not { } workers)
            {
                return RemoteErrors.WorkersUnknown;
            }

            if (!workers.Any(worker => worker.Key == confirmer))
            {
                return RemoteErrors.UnknownKey;
            }

            if (!reply.Yes)
            {
                EndCurrent(RemoteErrors.CodeEnded, RefusedLockout);
                return RemoteErrors.CodeEnded;
            }

            pairing.Confirmed = true;
            CompleteWhenReady(pairing);
            return pairing.Ended.IsCompletedSuccessfully ? pairing.Ended.Result : null;
        }
    }

    /// <summary>The device that started <paramref name="pairing"/> ended it, when it still runs: by a message after its
    /// answer or the end of its connection. That is its own cancel (<see cref="OwnCancelLockout"/>), unless the code
    /// has run out already and only its timer hasn't run yet.</summary>
    public void Cancel(Pairing pairing)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        lock (gate)
        {
            if (current == pairing)
            {
                CancelCurrent();
            }
        }
    }

    /// <summary>The timer for <see cref="AnswerTime"/> of <paramref name="pairing"/> fired: it ends with
    /// <see cref="RemoteErrors.CodeExpired"/> when it still runs without the waiting worker's answer. The timer is
    /// trusted, not the clock, which may still read a moment before the deadline.</summary>
    public void AnswerTimeUp(Pairing pairing)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        lock (gate)
        {
            if (current == pairing && !pairing.Answered)
            {
                RunOut(pairing.AnswerBy);
            }
        }
    }

    /// <summary>The timer for <see cref="Lifetime"/> of <paramref name="pairing"/> fired: it ends with
    /// <see cref="RemoteErrors.CodeExpired"/> when it still runs, whatever the clock reads.</summary>
    public void LifetimeUp(Pairing pairing)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        lock (gate)
        {
            if (current == pairing)
            {
                RunOut(pairing.EndsAt);
            }
        }
    }

    /// <summary>How long a device waits after its <paramref name="count"/>-th own cancel: 1 minute for the first, then
    /// 1, 2, 4, 8, 16 hours and at most <see cref="LongestOwnEndLockout"/>.</summary>
    public static TimeSpan OwnCancelLockout(int count)
    {
        if (count <= 1)
        {
            return OwnEndLockout;
        }

        // 2^5 hours is past the longest wait already, and a larger shift would overflow.
        return count - 2 >= 5 ? LongestOwnEndLockout : TimeSpan.FromHours(1 << (count - 2));
    }

    /// <summary>Calls <paramref name="take"/> for the paired worker with <paramref name="key"/> while nobody can remove
    /// it, or gives <c>null</c> with the reason.</summary>
    public T? Admit<T>(string key, Func<KnownWorker, T> take, out string error)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(take);
        lock (gate)
        {
            error = RemoteErrors.WorkersUnknown;
            if (Read() is not { } workers)
            {
                return null;
            }

            error = RemoteErrors.UnknownKey;
            return workers.FirstOrDefault(worker => worker.Key == key) is { } paired ? take(paired) : null;
        }
    }

    /// <summary>Removes the worker with <paramref name="id"/>: first from the saved list, then the running pairing ends
    /// and <paramref name="drop"/> gets its key. Gives <c>null</c>, or the reason why nothing changed:
    /// <see cref="WorkerChoice.Unknown"/>, <see cref="RemoteErrors.WorkersUnknown"/> or
    /// <see cref="RemoteErrors.NotSaved"/>.</summary>
    public string? Remove(string id, Action<string> drop)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(drop);
        lock (gate)
        {
            if (Read() is not { } workers)
            {
                return RemoteErrors.WorkersUnknown;
            }

            if (workers.FirstOrDefault(worker => worker.GetId() == id) is not { } removed)
            {
                return WorkerChoice.Unknown;
            }

            if (!Save([.. workers.Where(worker => worker.Key != removed.Key)]))
            {
                return RemoteErrors.NotSaved;
            }

            EndCurrent(RemoteErrors.CodeEnded);
            drop(removed.Key);
            return null;
        }
    }

    /// <summary>Why <paramref name="worker"/> may not get into <paramref name="workers"/>, or <c>null</c>.</summary>
    private static string? Refusal(ImmutableArray<KnownWorker> workers, KnownWorker worker)
    {
        ImmutableArray<KnownWorker> others = [.. workers.Where(other => other.Key != worker.Key)];
        if (others.Any(other => string.Equals(other.Name, worker.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return RemoteErrors.NameTaken;
        }

        return others.Length == workers.Length && workers.Length >= MaxPaired ? RemoteErrors.TooManyWorkers : null;
    }

    private ImmutableArray<KnownWorker>? Read()
    {
        ImmutableArray<KnownWorker>? workers = known.Read();
        lastKnown = workers ?? lastKnown;
        return workers;
    }

    private bool Save(ImmutableArray<KnownWorker> workers)
    {
        if (!known.Save(workers))
        {
            return false;
        }

        lastKnown = workers;
        return true;
    }

    private static bool NeedsConfirm(ImmutableArray<KnownWorker> workers, KnownWorker worker)
    {
        return workers.Length > 0 && !workers.Any(other => other.Key == worker.Key);
    }

    private void CompleteWhenReady(Pairing pairing)
    {
        if (!pairing.Answered || (pairing.NeedsConfirm && !pairing.Confirmed))
        {
            return;
        }

        // Read again: the list may have become unreadable, or a worker may have come into it, since the code was made.
        if (Read() is not { } workers)
        {
            EndCurrent(RemoteErrors.WorkersUnknown);
            return;
        }

        if (!pairing.Confirmed && NeedsConfirm(workers, pairing.Worker))
        {
            EndCurrent(RemoteErrors.CodeEnded);
            return;
        }

        if (Refusal(workers, pairing.Worker) is { } refusal)
        {
            EndCurrent(refusal);
            return;
        }

        ImmutableArray<KnownWorker> next =
            [.. workers.Where(worker => worker.Key != pairing.Worker.Key), pairing.Worker];
        if (!Save(next))
        {
            EndCurrent(RemoteErrors.NotSaved);
            return;
        }

        // A device that paired is trusted again: its next own cancel waits the first step.
        cancels.Remove(pairing.Source);
        EndCurrent(null);
    }

    private void EndCurrent(string? error)
    {
        Pairing? ended = current;
        current = null;
        ended?.End(error);
    }

    /// <summary>Ends the running pairing with <paramref name="error"/> and locks its device out for
    /// <paramref name="lockout"/> from <paramref name="from"/>, or from now when that is later.</summary>
    private void EndCurrent(string error, TimeSpan lockout, DateTimeOffset? from = null)
    {
        if (current is { } ended)
        {
            DateTimeOffset now = time.GetUtcNow();
            LockOut(ended.Source, (from is { } start && start > now ? start : now) + lockout);
        }

        EndCurrent(error);
    }

    /// <summary>The running pairing ran out at <paramref name="deadline"/>.</summary>
    private void RunOut(DateTimeOffset deadline)
    {
        EndCurrent(RemoteErrors.CodeExpired, RefusedLockout, deadline);
    }

    /// <summary>The device of the running pairing ended it itself. Before the deadline that counts as its own cancel,
    /// at or after it as a code that ran out, which changes no count.</summary>
    private void CancelCurrent()
    {
        if (current is not { } pairing)
        {
            return;
        }

        DateTimeOffset now = time.GetUtcNow();
        if (pairing.IsOver(now))
        {
            RunOut(now);
            return;
        }

        int count = CountCancel(pairing.Source, now);
        EndCurrent(RemoteErrors.CodeEnded, OwnCancelLockout(count));
    }

    /// <summary>Counts an own cancel of <paramref name="source"/> at <paramref name="now"/> and gives its number; a
    /// count whose last cancel is <see cref="OwnCancelMemory"/> old is forgotten first.</summary>
    private int CountCancel(string source, DateTimeOffset now)
    {
        int count = cancels.TryGetValue(source, out OwnCancels earlier) && now < earlier.Last + OwnCancelMemory
            ? earlier.Count + 1
            : 1;
        if (!cancels.ContainsKey(source) && cancels.Count >= MaxCancelCounts)
        {
            foreach (string forgotten in cancels.Where(one => now >= one.Value.Last + OwnCancelMemory)
                .Select(one => one.Key).ToArray())
            {
                cancels.Remove(forgotten);
            }

            if (cancels.Count >= MaxCancelCounts)
            {
                cancels.Remove(cancels.MinBy(one => one.Value.Last).Key);
            }
        }

        cancels[source] = new OwnCancels(count, now);
        return count;
    }

    private bool IsLockedOut(string source)
    {
        return lockouts.TryGetValue(source, out DateTimeOffset until) && time.GetUtcNow() < until;
    }

    private void LockOut(string source, DateTimeOffset until)
    {
        if (lockouts.TryGetValue(source, out DateTimeOffset earlier))
        {
            lockouts[source] = earlier > until ? earlier : until;
            return;
        }

        if (lockouts.Count >= MaxLockouts)
        {
            DateTimeOffset now = time.GetUtcNow();
            foreach (string expired in lockouts.Where(one => one.Value <= now).Select(one => one.Key).ToArray())
            {
                lockouts.Remove(expired);
            }
        }

        if (lockouts.Count >= MaxLockouts)
        {
            lockouts.Remove(lockouts.MinBy(one => one.Value).Key);
        }

        lockouts[source] = until;
    }

    /// <summary>How many own cancels a device made, and when its last one was.</summary>
    private readonly record struct OwnCancels(int Count, DateTimeOffset Last);
}
