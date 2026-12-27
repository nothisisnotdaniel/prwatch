namespace PRWatch.Tests;

/// <summary>One repository on GitHub in memory, for several machines (<see cref="Machine"/>): labels, pull requests with their
/// labels, label events with rising ids and comments, the pushes and the time of an answer. No network. A write that was
/// killed (<see cref="GitHubMachine.LandsLate"/>) still lands once <see cref="Clock"/> reaches its time.</summary>
internal sealed class FakeGitHub
{
    public const string Login = "owner-login";

    public static readonly TimeSpan LateBy = TimeSpan.FromSeconds(15);

    private readonly object gate = new();

    private readonly SortedDictionary<string, string> labels = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<int, GitHubPull> pulls = [];

    private readonly Dictionary<int, SortedSet<string>> onPulls = [];

    private readonly List<(int Number, GitHubLabelEvent Event)> events = [];

    private readonly List<(int Number, GitHubComment Comment)> comments = [];

    private readonly List<GitHubPush> pushes = [];

    private readonly List<(DateTimeOffset At, Action Write)> late = [];

    private long lastId;

    /// <summary>GitHub's own clock.</summary>
    public FakeClock Clock { get; } = new(FakeClock.DefaultNow);

    /// <summary>The connection of one worker process.</summary>
    public GitHubMachine Machine()
    {
        return new GitHubMachine(this);
    }

    /// <summary>Opens a PR, or pushes a head to it, with its entry in the activity.</summary>
    public void Push(int number, string head = WatcherRig.ShaA)
    {
        lock (gate)
        {
            pulls[number] = new GitHubPull(WatcherRig.Url(number), head);
            pushes.Insert(0, new GitHubPush(head, Clock.GetUtcNow()));
        }
    }

    public void ForgetPushes()
    {
        lock (gate)
        {
            pushes.Clear();
        }
    }

    public void Comment(int number, string body, string login = Login)
    {
        lock (gate)
        {
            comments.Add((number, new GitHubComment(++lastId, login, Clock.GetUtcNow(), body)));
        }
    }

    /// <summary>Makes a label or changes its description.</summary>
    public void SetLabel(string name, string description)
    {
        lock (gate)
        {
            labels[name] = description;
        }
    }

    public string? Description(string name)
    {
        lock (gate)
        {
            return labels.GetValueOrDefault(name);
        }
    }

    public IReadOnlyList<string> Labels()
    {
        lock (gate)
        {
            return [.. labels.Keys];
        }
    }

    public IReadOnlyList<string> LabelsOn(int number)
    {
        lock (gate)
        {
            Land();
            return [.. On(number)];
        }
    }

    public void Tag(int number, string label)
    {
        lock (gate)
        {
            labels.TryAdd(label, "");
            if (On(number).Add(label))
            {
                events.Add((number, new GitHubLabelEvent(++lastId, true, label, Clock.GetUtcNow())));
            }
        }
    }

    public void Untag(int number, string label)
    {
        lock (gate)
        {
            if (On(number).Remove(label))
            {
                events.Add((number, new GitHubLabelEvent(++lastId, false, label, Clock.GetUtcNow())));
            }
        }
    }

    /// <summary>One call as a whole, after the late writes whose time has come.</summary>
    internal T Do<T>(Func<FakeGitHub, T> call)
    {
        lock (gate)
        {
            Land();
            return call(this);
        }
    }

    internal void Later(Action write)
    {
        lock (gate)
        {
            late.Add((Clock.GetUtcNow() + LateBy, write));
        }
    }

    internal GitHubLabel? Label(string name)
    {
        return labels.TryGetValue(name, out string? description) ? new GitHubLabel(name, description) : null;
    }

    internal GitHubPull? Pull(int number)
    {
        return pulls.GetValueOrDefault(number);
    }

    internal GitHubLabels LabelList(int number)
    {
        return new GitHubLabels([.. On(number).Select(name => new GitHubLabel(name, labels[name]))], Clock.GetUtcNow());
    }

    internal IReadOnlyList<GitHubLabelEvent> Events(int number)
    {
        return [.. events.Where(item => item.Number == number).Select(item => item.Event)];
    }

    internal IReadOnlyList<GitHubComment> Comments(int number)
    {
        return [.. comments.Where(item => item.Number == number).Select(item => item.Comment)];
    }

    internal IReadOnlyList<GitHubPush> Pushes()
    {
        return [.. pushes];
    }

    private SortedSet<string> On(int number)
    {
        if (!onPulls.TryGetValue(number, out SortedSet<string>? on))
        {
            onPulls[number] = on = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return on;
    }

    private void Land()
    {
        DateTimeOffset now = Clock.GetUtcNow();
        foreach ((DateTimeOffset At, Action Write) item in late.Where(item => item.At <= now).ToList())
        {
            late.Remove(item);
            item.Write();
        }
    }
}

/// <summary>What one worker process does on <see cref="FakeGitHub"/>. Each call is recorded by its name; the test can fail it,
/// hold it before or after its effect, or let the process die in it.</summary>
internal sealed class GitHubMachine : IGitHubCalls
{
    private readonly object gate = new();

    private readonly FakeGitHub gitHub;

    private readonly List<string> calls = [];

    private volatile bool isDead;

    public GitHubMachine(FakeGitHub gitHub)
    {
        this.gitHub = gitHub;
    }

    /// <summary>The method names of the calls so far, without <c>Async</c>.</summary>
    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (gate)
            {
                return [.. calls];
            }
        }
    }

    /// <summary>Awaited before a call has any effect, given its name.</summary>
    public Func<string, Task> Before { get; set; } = _ => Task.CompletedTask;

    /// <summary>Awaited between a call's effect and its answer.</summary>
    public Func<string, Task> After { get; set; } = _ => Task.CompletedTask;

    /// <summary>True for a call that fails without any effect.</summary>
    public Func<string, bool> Fails { get; set; } = _ => false;

    /// <summary>True for a write that is killed and lands <see cref="FakeGitHub.LateBy"/> later.</summary>
    public Func<string, bool> LandsLate { get; set; } = _ => false;

    /// <summary>The process is gone: no call of it, not even a held one, does anything any more.</summary>
    public bool IsDead
    {
        get => isDead;
        set => isDead = value;
    }

    public Task<GitHubLabelAnswer?> ReadLabelAsync(GitHubPlace place, string name, CancellationToken cancellationToken)
    {
        return Read<GitHubLabelAnswer>("ReadLabel", hub => new GitHubLabelAnswer(hub.Label(name)), cancellationToken);
    }

    public Task<GitHubPull?> ReadPullAsync(GitHubPlace place, int number, CancellationToken cancellationToken)
    {
        return Read("ReadPull", hub => hub.Pull(number), cancellationToken);
    }

    public Task<GitHubLabels?> ReadLabelsAsync(GitHubPlace place, int number, CancellationToken cancellationToken)
    {
        return Read<GitHubLabels>("ReadLabels", hub => hub.LabelList(number), cancellationToken);
    }

    public Task<IReadOnlyList<GitHubLabelEvent>?> ReadEventsAsync(GitHubPlace place, int number,
        CancellationToken cancellationToken)
    {
        return Read<IReadOnlyList<GitHubLabelEvent>>("ReadEvents", hub => hub.Events(number), cancellationToken);
    }

    public Task<IReadOnlyList<GitHubComment>?> ReadCommentsAsync(GitHubPlace place, int number,
        CancellationToken cancellationToken)
    {
        return Read<IReadOnlyList<GitHubComment>>("ReadComments", hub => hub.Comments(number), cancellationToken);
    }

    public Task<IReadOnlyList<GitHubPush>?> ReadPushesAsync(GitHubPlace place, CancellationToken cancellationToken)
    {
        return Read<IReadOnlyList<GitHubPush>>("ReadPushes", hub => hub.Pushes(), cancellationToken);
    }

    public Task<string?> ReadLoginAsync(GitHubPlace place, CancellationToken cancellationToken)
    {
        return Read<string>("ReadLogin", _ => FakeGitHub.Login, cancellationToken);
    }

    public Task<bool> CreateLabelAsync(GitHubPlace place, string name, string description,
        CancellationToken cancellationToken)
    {
        return Write("CreateLabel", () => gitHub.SetLabel(name, description), cancellationToken);
    }

    public Task<bool> DescribeLabelAsync(GitHubPlace place, string name, string description,
        CancellationToken cancellationToken)
    {
        return Write("DescribeLabel", () => gitHub.SetLabel(name, description), cancellationToken);
    }

    public Task<bool> AddLabelAsync(GitHubPlace place, int number, string name, CancellationToken cancellationToken)
    {
        return Write("AddLabel", () => gitHub.Tag(number, name), cancellationToken);
    }

    public Task<bool> RemoveLabelAsync(GitHubPlace place, int number, string name, CancellationToken cancellationToken)
    {
        return Write("RemoveLabel", () => gitHub.Untag(number, name), cancellationToken);
    }

    private async Task<T?> Read<T>(string name, Func<FakeGitHub, T?> read, CancellationToken cancellationToken)
        where T : class
    {
        await Enter(name, cancellationToken);
        if (Fails(name))
        {
            return null;
        }

        T? answer = gitHub.Do(read);
        await Leave(name, cancellationToken);
        return answer;
    }

    private async Task<bool> Write(string name, Action write, CancellationToken cancellationToken)
    {
        await Enter(name, cancellationToken);
        if (LandsLate(name))
        {
            gitHub.Later(write);
            return false;
        }

        if (Fails(name))
        {
            return false;
        }

        gitHub.Do(_ =>
        {
            write();
            return true;
        });
        await Leave(name, cancellationToken);
        return true;
    }

    private async Task Enter(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Live();
        lock (gate)
        {
            calls.Add(name);
        }

        await Before(name);
        await Live();
    }

    private async Task Leave(string name, CancellationToken cancellationToken)
    {
        await After(name);
        await Live();
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Never ends in a process that is gone.</summary>
    private Task Live()
    {
        return IsDead ? new TaskCompletionSource().Task : Task.CompletedTask;
    }
}
