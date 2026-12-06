namespace PRWatch.Tests;

/// <summary>A repository check for tests that starts no process: it records every call and answers
/// <see cref="Answer"/> (<c>null</c> = reachable by default). <see cref="Hold"/> makes it wait until the test
/// releases it or the check is cancelled; <see cref="Entered"/> completes when a held check was entered.</summary>
internal sealed class FakeRepositoryCheck : IRepositoryCheck
{
    private readonly object gate = new();

    private readonly List<string> calls = [];

    /// <summary>The answer per PR (<c>&lt;project&gt;-&lt;n&gt;</c>).</summary>
    public Func<string, string?> Answer { get; set; } = _ => null;

    public TaskCompletionSource? Hold { get; set; }

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The checked PRs (<c>&lt;project&gt;-&lt;n&gt;</c>), in order.</summary>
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

    public async Task<string?> CheckAsync(string root, string project, int number, CancellationToken cancellationToken)
    {
        string key = PrRules.PrFolder(project, number);
        lock (gate)
        {
            calls.Add(key);
        }

        if (Hold is { } hold)
        {
            Entered.TrySetResult();
            await hold.Task.WaitAsync(cancellationToken);
        }

        return Answer(key);
    }
}
