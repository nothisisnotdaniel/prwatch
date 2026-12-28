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
    public Pairing(KnownWorker worker, string code, bool needsConfirm, DateTimeOffset endsAt)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(code);
        Worker = worker;
        Code = code;
        NeedsConfirm = needsConfirm;
        EndsAt = endsAt;
    }

    public KnownWorker Worker { get; }

    public string Code { get; }

    /// <summary>A worker that is paired already must confirm this one.</summary>
    public bool NeedsConfirm { get; }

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
}

/// <summary>The one pairing that may run at a time, in memory only. Its code counts once and for
/// <see cref="Lifetime"/>. While no worker is known, the waiting worker's own user completes it; after that also a paired
/// worker must confirm it. A worker that is paired already may pair again, for a new name, without another one. Its lock
/// also guards the list of paired workers: who gets a place (<see cref="Admit"/>) and who is removed
/// (<see cref="Remove"/>).</summary>
internal sealed class Pairings
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>With this many paired workers a new one is refused. A longer list, from before this limit, still
    /// counts.</summary>
    public const int MaxPaired = 20;

    private readonly object gate = new();

    private readonly IKnownWorkers known;

    private readonly RemoteRandom random;

    private readonly TimeProvider time;

    private Pairing? current;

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
                if (current is not null && time.GetUtcNow() >= current.EndsAt)
                {
                    EndCurrent(RemoteErrors.CodeExpired);
                }

                return current;
            }
        }
    }

    /// <summary>Starts a pairing for <paramref name="worker"/>, or gives <c>null</c> with the reason.</summary>
    public Pairing? Start(KnownWorker worker, out string error)
    {
        ArgumentNullException.ThrowIfNull(worker);
        lock (gate)
        {
            error = RemoteErrors.WorkersUnknown;
            if (Read() is not { } workers)
            {
                return null;
            }

            if (Current is not null)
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
            current = new Pairing(worker, random.Code(), NeedsConfirm(workers, worker), time.GetUtcNow() + Lifetime);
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
                EndCurrent(RemoteErrors.CodeEnded);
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
                EndCurrent(RemoteErrors.CodeEnded);
                return RemoteErrors.CodeEnded;
            }

            pairing.Confirmed = true;
            CompleteWhenReady(pairing);
            return pairing.Ended.IsCompletedSuccessfully ? pairing.Ended.Result : null;
        }
    }

    /// <summary>Ends <paramref name="pairing"/>, when it still runs, with <paramref name="error"/>.</summary>
    public void End(Pairing pairing, string error)
    {
        ArgumentNullException.ThrowIfNull(pairing);
        lock (gate)
        {
            if (current == pairing)
            {
                EndCurrent(error);
            }
        }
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
        EndCurrent(Save(next) ? null : RemoteErrors.NotSaved);
    }

    private void EndCurrent(string? error)
    {
        Pairing? ended = current;
        current = null;
        ended?.End(error);
    }
}
