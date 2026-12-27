using System.Text;
using PRWatch.Link;

namespace PRWatch;

/// <summary>Claims a PR with this machine's own label (<see cref="TagLabel"/>), as <c>docs/review-tag.md</c> tells. Only its
/// own worker ever writes, sets or removes a label. A machine starts only after its label is on the PR and it has then seen no
/// live tag that was set earlier. Ages are measured with GitHub's clock; how long a claim holds (<see cref="RunTime"/>), with
/// this machine's, which counts sleep. Any call that fails ends the claim.</summary>
internal sealed class ReviewTag : IReviewTag
{
    public const string IdFileName = "machine-id";

    private const int MaxIdBytes = 64;

    /// <summary>A tag without a sign of life for this long may be taken over.</summary>
    public static readonly TimeSpan LiveTime = TimeSpan.FromMinutes(30);

    /// <summary>How long after the last sign of its tag a machine may start or keep a run.</summary>
    public static readonly TimeSpan RunTime = TimeSpan.FromMinutes(25);

    /// <summary>Between the answer that the label was set and the second read: a removal whose call was killed can still
    /// land, and a read can lag behind a write.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(15);

    /// <summary>How far ahead of GitHub's answer a renewal's time may be.</summary>
    private static readonly TimeSpan MaxAhead = TimeSpan.FromMinutes(1);

    private readonly string folder;

    private readonly IGitHubCalls calls;

    private readonly TimeProvider time;

    private readonly string machineName;

    /// <summary><paramref name="folder"/> is the data folder; <paramref name="machineName"/> names the machine while it has
    /// no paired name.</summary>
    public ReviewTag(string folder, IGitHubCalls calls, TimeProvider time, string machineName)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(machineName);
        this.folder = folder;
        this.calls = calls;
        this.time = time;
        this.machineName = machineName;
    }

    public async Task<TagAnswer> ClaimAsync(ReviewPick pick, string root, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pick);
        ArgumentNullException.ThrowIfNull(root);
        DateTimeOffset from = time.GetUtcNow();
        if (pick.Url is null || ReadOrMakeId() is not { } id)
        {
            return TagAnswer.Failed;
        }

        TagClaim claim = new(calls, time, new GitHubPlace(root, pick.Project), pick.Number, OwnLabel(id), id, from);
        GitHubLabelAnswer? own = await calls.ReadLabelAsync(claim.Place, claim.Label, cancellationToken);
        if (own is null || (own.Label is { } label && TagLabel.IsOfAnother(label.Description, id)))
        {
            return TagAnswer.Failed;
        }

        TagAnswer answer = TagAnswer.Failed;
        try
        {
            answer = await TakeAsync(claim, pick, own.Label is not null, cancellationToken);
            return answer;
        }
        finally
        {
            if (answer.Claim is null)
            {
                await claim.TakeOffAsync();
            }
        }
    }

    /// <summary>Steps 2 to 4 of the claim.</summary>
    private async Task<TagAnswer> TakeAsync(TagClaim claim, ReviewPick pick, bool hasLabel,
        CancellationToken cancellationToken)
    {
        GitHubPlace place = claim.Place;
        int number = pick.Number;
        if (await calls.ReadPullAsync(place, number, cancellationToken) is not { } pull
            || !string.Equals(pull.Url, pick.Url, StringComparison.OrdinalIgnoreCase)
            || pull.HeadSha != pick.HeadSha
            || await calls.ReadLabelsAsync(place, number, cancellationToken) is not { } before
            || await calls.ReadEventsAsync(place, number, cancellationToken) is not { } eventsBefore)
        {
            return TagAnswer.Failed;
        }

        if (before.Labels.Any(label => TagLabel.IsSame(label.Name, claim.Label))
            && !await calls.RemoveLabelAsync(place, number, claim.Label, cancellationToken))
        {
            return TagAnswer.Failed;
        }

        if (First(LiveTags(before, eventsBefore, number).Where(tag => !TagLabel.IsSame(tag.Label, claim.Label))) is { } other)
        {
            return new TagAnswer(null, PrWaiting.Tagged, TagLabel.MachineOf(other.Label));
        }

        if (await StopForRoundsAsync(claim, pick, eventsBefore, handOn: false, cancellationToken) is { } covered)
        {
            return covered;
        }

        if (!hasLabel
            && !await calls.CreateLabelAsync(place, claim.Label, TagLabel.Describe(claim.Id), cancellationToken))
        {
            claim.WasNeverSet();
            return TagAnswer.Failed;
        }

        if (!await calls.AddLabelAsync(place, number, claim.Label, cancellationToken))
        {
            return TagAnswer.Failed;
        }

        await Task.Delay(SettleTime, time, cancellationToken);
        if (await calls.ReadLabelsAsync(place, number, cancellationToken) is not { } after
            || await calls.ReadEventsAsync(place, number, cancellationToken) is not { } eventsAfter)
        {
            return TagAnswer.Failed;
        }

        // The own tag counts only with the event of this very add: an older one would win against a tag set since.
        long lastBefore = eventsBefore.Select(item => item.Id).DefaultIfEmpty(0).Max();
        List<LiveTag> live = LiveTags(after, eventsAfter, number);
        LiveTag? own = live.Find(tag => TagLabel.IsSame(tag.Label, claim.Label) && tag.EventId > lastBefore);
        LiveTag? first = First(live.Where(tag => !TagLabel.IsSame(tag.Label, claim.Label)));
        if (first is not null && (own is null || first.EventId < own.EventId))
        {
            return new TagAnswer(null, PrWaiting.Tagged, TagLabel.MachineOf(first.Label));
        }

        if (own is null)
        {
            return TagAnswer.Failed;
        }

        return await StopForRoundsAsync(claim, pick, eventsAfter, handOn: true, cancellationToken)
            ?? new TagAnswer(claim, null, null);
    }

    /// <summary>Reads the rounds of other machines and says why the PR has to wait: one covers its head and nobody asked for a
    /// run, or they can't be read. With <paramref name="handOn"/> it also writes them for the review, or deletes an old file. A
    /// merge gets no rounds.</summary>
    private async Task<TagAnswer?> StopForRoundsAsync(TagClaim claim, ReviewPick pick,
        IReadOnlyList<GitHubLabelEvent> events, bool handOn, CancellationToken cancellationToken)
    {
        bool isMerge = pick.Request == RequestWriter.Merge;
        IReadOnlyList<EarlierRound> rounds = [];
        if (!isMerge && (handOn || pick.Request is null) && EarlierRounds.HasOtherTag(events, claim.Label))
        {
            if (await calls.ReadLoginAsync(claim.Place, cancellationToken) is not { } login
                || await calls.ReadCommentsAsync(claim.Place, pick.Number, cancellationToken) is not { } comments)
            {
                return TagAnswer.Failed;
            }

            rounds = EarlierRounds.Find(events, comments, login, claim.Label);
        }

        if (rounds.Count > 0 && pick.Request is null)
        {
            if (await calls.ReadPushesAsync(claim.Place, cancellationToken) is not { } pushes)
            {
                return TagAnswer.Failed;
            }

            if (EarlierRounds.Covering(rounds, pushes, pick.HeadSha) is { } covering)
            {
                return new TagAnswer(null, PrWaiting.ReviewedElsewhere, TagLabel.MachineOf(covering.Label));
            }
        }

        if (!handOn)
        {
            return null;
        }

        claim.HasEarlierRounds = rounds.Count > 0;
        return EarlierRounds.Save(claim.Place.Root, pick.Project, pick.Number, rounds) ? null : TagAnswer.Failed;
    }

    /// <summary>The tags on the PR that are younger than <see cref="LiveTime"/>. One whose last event is missing or is a
    /// removal (a read that lags) counts as live and as the first.</summary>
    private static List<LiveTag> LiveTags(GitHubLabels labels, IReadOnlyList<GitHubLabelEvent> events, int number)
    {
        List<LiveTag> live = [];
        foreach (GitHubLabel label in labels.Labels.Where(label => TagLabel.IsTag(label.Name)))
        {
            GitHubLabelEvent? last = events.Where(item => TagLabel.IsSame(item.Label, label.Name)).MaxBy(item => item.Id);
            if (last is not { Added: true })
            {
                live.Add(new LiveTag(label.Name, 0));
                continue;
            }

            DateTimeOffset sign = last.At;
            if (TagLabel.RenewedAt(label.Description, number) is { } renewed
                && renewed > sign
                && renewed <= labels.Now + MaxAhead)
            {
                sign = renewed;
            }

            if (labels.Now - sign < LiveTime)
            {
                live.Add(new LiveTag(label.Name, last.Id));
            }
        }

        return live;
    }

    private static LiveTag? First(IEnumerable<LiveTag> tags)
    {
        return tags.MinBy(tag => tag.EventId);
    }

    private string OwnLabel(Guid id)
    {
        string paired = new RemoteFiles(folder).ReadTarget().Name;
        return TagLabel.For(paired.Length > 0 ? paired : RemoteForms.DefaultName(machineName), id);
    }

    /// <summary>This machine's GUID, made once; <c>null</c> when the file can't be used or a new one can't be saved.</summary>
    private Guid? ReadOrMakeId()
    {
        if (!PrivateFolder.MakeOrCheck(folder))
        {
            return null;
        }

        switch (PrivateFolder.Read(folder, IdFileName, MaxIdBytes, out byte[] bytes))
        {
            case PrivateEntry.Read:
                return Guid.TryParseExact(Encoding.ASCII.GetString(bytes).TrimEnd('\n'), "D", out Guid id)
                    && id != Guid.Empty
                        ? id
                        : null;
            case PrivateEntry.Missing:
                Guid made = Guid.NewGuid();
                return PrivateFolder.Create(folder, IdFileName, Encoding.ASCII.GetBytes(made.ToString("D") + "\n"))
                    ? made
                    : null;
            default:
                return null;
        }
    }

    private sealed record LiveTag(string Label, long EventId);

    /// <summary>One claim, with the time from which its <see cref="RunTime"/> counts.</summary>
    private sealed class TagClaim : ITagClaim
    {
        private readonly IGitHubCalls calls;

        private readonly TimeProvider time;

        private readonly int number;

        private readonly object gate = new();

        private DateTimeOffset from;

        private bool over;

        private bool neverSet;

        public TagClaim(IGitHubCalls calls, TimeProvider time, GitHubPlace place, int number, string label, Guid id,
            DateTimeOffset from)
        {
            this.calls = calls;
            this.time = time;
            this.number = number;
            this.from = from;
            Place = place;
            Label = label;
            Id = id;
        }

        public GitHubPlace Place { get; }

        public string Label { get; }

        public Guid Id { get; }

        public bool HasEarlierRounds { get; set; }

        public bool IsOver
        {
            get
            {
                lock (gate)
                {
                    TimeSpan passed = time.GetUtcNow() - from;
                    over = over || passed < TimeSpan.Zero || passed >= RunTime;
                    return over;
                }
            }
        }

        /// <summary>The label could not even be made, so there is nothing to take off.</summary>
        public void WasNeverSet()
        {
            neverSet = true;
        }

        public async Task<TagRenewal> RenewAsync(CancellationToken cancellationToken)
        {
            DateTimeOffset start = time.GetUtcNow();
            if (IsOver)
            {
                return TagRenewal.Over;
            }

            if (await calls.ReadLabelsAsync(Place, number, cancellationToken) is not { } labels)
            {
                return TagRenewal.Failed;
            }

            if (!labels.Labels.Any(label => TagLabel.IsSame(label.Name, Label)))
            {
                return TagRenewal.Gone;
            }

            // After a long sleep another machine may have the PR by now.
            if (IsOver)
            {
                return TagRenewal.Over;
            }

            bool written = await calls.DescribeLabelAsync(
                Place, Label, TagLabel.Describe(Id, number, labels.Now), cancellationToken);
            lock (gate)
            {
                if (IsOver)
                {
                    return TagRenewal.Over;
                }

                if (written)
                {
                    from = start;
                }
            }

            return written ? TagRenewal.Renewed : TagRenewal.Failed;
        }

        public async Task TakeOffAsync()
        {
            if (neverSet)
            {
                return;
            }

            try
            {
                await calls.RemoveLabelAsync(Place, number, Label, CancellationToken.None);
            }
            catch (Exception exception) when (StoreWrites.IsNonFatal(exception))
            {
                // Best effort: without renewals the tag runs out by itself.
            }
        }
    }
}
