using System.Collections.Immutable;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>Keeps the taps that were made while their worker is away, sends them when it is back and forgets them
/// (<c>docs/waiting-taps.md</c>). Nothing here decides that a tap counts: the worker judges each one itself, and this
/// side's own checks only give the user an early answer. It logs nothing.</summary>
internal sealed class WaitingTaps
{
    /// <summary>How long after one try the next one comes while a tap waits for a connected worker.</summary>
    public static readonly TimeSpan SendEvery = TimeSpan.FromSeconds(10);

    /// <summary>The most taps that are kept, the ended ones included.</summary>
    public const int MaxTaps = 100;

    /// <summary>How long an ended tap is shown.</summary>
    private static readonly TimeSpan EndedKept = TimeSpan.FromHours(24);

    private readonly object gate = new();

    private readonly IWaitingTaps file;

    private readonly TimeProvider time;

    private readonly IKnownWorkers? known;

    /// <summary>The connections that taps are sent through now.</summary>
    private readonly List<Sender> senders = [];

    /// <param name="file">The taps.</param>
    /// <param name="time">The clock.</param>
    /// <param name="known">The paired machines; <c>null</c> on one machine.</param>
    public WaitingTaps(IWaitingTaps file, TimeProvider time, IKnownWorkers? known = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(time);
        this.file = file;
        this.time = time;
        this.known = known;
    }

    /// <summary>Saves <paramref name="tap"/> for <paramref name="worker"/> and has it sent at once when that worker is
    /// connected. Gives <c>null</c>, or the code why nothing is kept.</summary>
    public string? Keep(string? worker, TapBody tap)
    {
        ArgumentNullException.ThrowIfNull(tap);
        WaitingMark mark = tap.Waiting ?? throw new ArgumentException("not a waiting tap", nameof(tap));
        lock (gate)
        {
            DateTimeOffset now = time.GetUtcNow();
            if ((now - mark.TappedAt).Duration() > WaitingMark.MaxClockGap)
            {
                return RequestErrors.TapClock;
            }

            // Under this lock, so that a machine that is being removed gets no tap after its taps are gone.
            if (worker is not null && known?.Read() is { } paired && paired.All(item => item.GetId() != worker))
            {
                return WorkerChoice.Unknown;
            }

            if (ReadCurrent(now) is not { } taps)
            {
                return WaitingErrors.NotSaved;
            }

            PrRequest request = tap.Request;
            if (taps.Any(item => item.Error is null && IsFor(item, worker, request)))
            {
                return WaitingErrors.TapWaiting;
            }

            taps = [.. taps.Where(item => !IsFor(item, worker, request))];
            if (taps.Length >= MaxTaps)
            {
                return WaitingErrors.TooMany;
            }

            KeptTap kept = new()
            {
                Worker = worker,
                Root = request.Root,
                Project = request.Project,
                Number = request.Number,
                Action = request.Consent ? PrActions.Consent : request.Action,
                Commit = request.HeadSha,
                Id = mark.Id,
                TappedAt = mark.TappedAt,
                FaceId = tap.FaceId,
                Error = null,
                EndedAt = null,
            };
            if (!file.Save(taps.Add(kept)))
            {
                return WaitingErrors.NotSaved;
            }

            foreach (Sender sender in senders.Where(sender => sender.Worker == worker))
            {
                sender.Kept.TrySetResult();
            }

            return null;
        }
    }

    /// <summary>The taps of <paramref name="worker"/>, the oldest first, or <c>null</c> when they can't be
    /// told.</summary>
    public ImmutableArray<KeptTap>? For(string? worker)
    {
        lock (gate)
        {
            return ReadCurrent(time.GetUtcNow()) is { } taps
                ? [.. taps.Where(tap => tap.Worker == worker).OrderBy(tap => tap.TappedAt)
                    .ThenBy(tap => tap.Id, StringComparer.Ordinal)]
                : null;
        }
    }

    /// <summary>Forgets an ended tap of the pull request that <paramref name="request"/>, a tap the worker took,
    /// names.</summary>
    public void DropEnded(string? worker, PrRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Change(tap => tap.Error is not null && IsFor(tap, worker, request) ? null : tap);
    }

    /// <summary>Forgets every tap of a machine that was removed.</summary>
    public void Remove(string worker)
    {
        ArgumentNullException.ThrowIfNull(worker);
        Change(tap => tap.Worker == worker ? null : tap);
    }

    /// <summary>Sends the waiting taps of <paramref name="worker"/> through <paramref name="link"/>, one at a time and
    /// the oldest first: now, when another one is kept, and every <see cref="SendEvery"/> while one waits, until
    /// <paramref name="ended"/> says that the connection is gone.</summary>
    public async Task SendAsync(string? worker, IWorkerLink link, CancellationToken ended)
    {
        ArgumentNullException.ThrowIfNull(link);
        Sender mine = new(worker);
        lock (gate)
        {
            senders.Add(mine);
        }

        try
        {
            while (!ended.IsCancellationRequested)
            {
                Task kept = mine.Renew(gate);
                await SendEachAsync(worker, link, ended);
                try
                {
                    await kept.WaitAsync(HasWaiting(worker) ? SendEvery : Timeout.InfiniteTimeSpan, time, ended);
                }
                catch (TimeoutException)
                {
                    // Time for the next try.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The connection ended.
        }
        finally
        {
            lock (gate)
            {
                senders.Remove(mine);
            }
        }
    }

    /// <summary>Sends each waiting tap once, up to the first that gets no answer.</summary>
    private async Task SendEachAsync(string? worker, IWorkerLink link, CancellationToken ended)
    {
        HashSet<string> sent = new(StringComparer.Ordinal);
        while (!ended.IsCancellationRequested
            && For(worker)?.FirstOrDefault(tap => tap.Error is null && !sent.Contains(tap.Id)) is { } tap)
        {
            sent.Add(tap.Id);
            bool isConsent = tap.Action == PrActions.Consent;
            TapBody body = new()
            {
                Request = new PrRequest(tap.Root, isConsent ? PrActions.Review : tap.Action, tap.Project, tap.Number,
                    tap.Commit, isConsent),
                FaceId = tap.FaceId,
                Waiting = new WaitingMark { Id = tap.Id, TappedAt = tap.TappedAt },
            };
            RequestAnswer answer;
            try
            {
                answer = await link.SubmitRequestAsync(
                    new RequestCommand { Action = body.Request.Action, Body = body.Write() });
            }
            catch (WorkerLinkException)
            {
                // The worker may have taken it: the next try tells, because no tap counts twice.
                return;
            }

            Finish(tap, answer);
        }
    }

    /// <summary>Forgets a tap that was carried out and ends one that was refused for good. One with
    /// <see cref="RequestErrors.NotYet"/>, or an answer that no worker gives, goes on waiting.</summary>
    private void Finish(KeptTap sent, RequestAnswer answer)
    {
        if (answer.Error is { } error
            && (error == RequestErrors.NotYet || !RequestErrors.All.Contains(error, StringComparer.Ordinal)))
        {
            return;
        }

        DateTimeOffset now = time.GetUtcNow();
        Change(tap => tap.Worker != sent.Worker || tap.Id != sent.Id || tap.Error is not null ? tap
            : answer.Error is null ? null
            : tap with { FaceId = null, Error = answer.Error, EndedAt = now });
    }

    /// <summary>False only when it is sure that no tap of <paramref name="worker"/> waits.</summary>
    private bool HasWaiting(string? worker)
    {
        return For(worker) is not { } taps || taps.Any(tap => tap.Error is null);
    }

    /// <summary>Saves the taps as <paramref name="next"/> gives them, without those it gives <c>null</c> for. A list
    /// that can't be read stays as it is.</summary>
    private void Change(Func<KeptTap, KeptTap?> next)
    {
        lock (gate)
        {
            if (ReadCurrent(time.GetUtcNow()) is { } taps)
            {
                SaveChanged(taps, [.. taps.Select(next).OfType<KeptTap>()]);
            }
        }
    }

    /// <summary>The taps as they are at <paramref name="now"/>, saved when that changed them: one that is 24 hours old
    /// has expired, and one that ended 24 hours ago is gone. Call it under the lock.</summary>
    private ImmutableArray<KeptTap>? ReadCurrent(DateTimeOffset now)
    {
        if (file.Read() is not { } taps)
        {
            return null;
        }

        ImmutableArray<KeptTap> current =
        [
            .. taps
                .Select(tap => tap.Error is null && now - tap.TappedAt >= WaitingMark.Lifetime
                    ? tap with
                    {
                        FaceId = null,
                        Error = RequestErrors.TapExpired,
                        EndedAt = tap.TappedAt + WaitingMark.Lifetime,
                    }
                    : tap)
                .Where(tap => tap.EndedAt is not { } endedAt || now - endedAt < EndedKept),
        ];
        SaveChanged(taps, current);
        return current;
    }

    /// <summary>A failed save changes nothing: the worker's answer to the next try is the same.</summary>
    private void SaveChanged(ImmutableArray<KeptTap> before, ImmutableArray<KeptTap> after)
    {
        if (!before.SequenceEqual(after))
        {
            _ = file.Save(after);
        }
    }

    private static bool IsFor(KeptTap tap, string? worker, PrRequest request)
    {
        return tap.Worker == worker && tap.Root == request.Root && tap.Project == request.Project
            && tap.Number == request.Number;
    }

    /// <summary>One connection that taps are sent through.</summary>
    private sealed class Sender
    {
        public Sender(string? worker)
        {
            Worker = worker;
        }

        public string? Worker { get; }

        /// <summary>Done when a tap was kept since the last <see cref="Renew"/>.</summary>
        public TaskCompletionSource Kept { get; private set; } = New();

        public Task Renew(object gate)
        {
            lock (gate)
            {
                Kept = New();
                return Kept.Task;
            }
        }

        private static TaskCompletionSource New()
        {
            return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
