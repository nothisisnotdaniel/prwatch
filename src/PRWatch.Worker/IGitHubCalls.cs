namespace PRWatch;

/// <summary>Where a GitHub call belongs: the project's own repo below a factory root.</summary>
internal sealed record GitHubPlace(string Root, string Project);

/// <summary>A label as GitHub shows it; <see cref="Description"/> is empty when it has none.</summary>
internal sealed record GitHubLabel(string Name, string Description);

/// <summary>The answer to a read of the own label: <see cref="Label"/> is <c>null</c> when there is none (a 404).</summary>
internal sealed record GitHubLabelAnswer(GitHubLabel? Label);

/// <summary>The labels of a PR and the time GitHub gave the answer (its <c>Date</c> header).</summary>
internal sealed record GitHubLabels(IReadOnlyList<GitHubLabel> Labels, DateTimeOffset Now);

/// <summary>What the claim compares of a PR: its page and its head.</summary>
internal sealed record GitHubPull(string Url, string HeadSha);

/// <summary>A label put on a PR (<see cref="Added"/>) or taken off. <see cref="Id"/> rises with every event.</summary>
internal sealed record GitHubLabelEvent(long Id, bool Added, string Label, DateTimeOffset At);

/// <summary>A comment on a PR.</summary>
internal sealed record GitHubComment(long Id, string Login, DateTimeOffset At, string Body);

/// <summary>A push or a new branch in the repo: the commit after it and when it happened.</summary>
internal sealed record GitHubPush(string After, DateTimeOffset At);

/// <summary>The few GitHub calls <see cref="ReviewTag"/> makes (<see cref="GitHubCalls"/> in production). A read is
/// <c>null</c>, and a write false, when the call failed, took too long, or its answer was too large or could not be read.
/// Cancelling ends the call and throws <see cref="OperationCanceledException"/>. Everything read is text of others: data
/// only.</summary>
internal interface IGitHubCalls
{
    /// <summary>The label <paramref name="name"/> of the repo.</summary>
    public Task<GitHubLabelAnswer?> ReadLabelAsync(GitHubPlace place, string name, CancellationToken cancellationToken);

    public Task<GitHubPull?> ReadPullAsync(GitHubPlace place, int number, CancellationToken cancellationToken);

    public Task<GitHubLabels?> ReadLabelsAsync(GitHubPlace place, int number, CancellationToken cancellationToken);

    /// <summary>The PR's <c>labeled</c> and <c>unlabeled</c> events.</summary>
    public Task<IReadOnlyList<GitHubLabelEvent>?> ReadEventsAsync(GitHubPlace place, int number,
        CancellationToken cancellationToken);

    public Task<IReadOnlyList<GitHubComment>?> ReadCommentsAsync(GitHubPlace place, int number,
        CancellationToken cancellationToken);

    /// <summary>The newest pushes of the repo.</summary>
    public Task<IReadOnlyList<GitHubPush>?> ReadPushesAsync(GitHubPlace place, CancellationToken cancellationToken);

    /// <summary>The login <c>gh</c> uses.</summary>
    public Task<string?> ReadLoginAsync(GitHubPlace place, CancellationToken cancellationToken);

    public Task<bool> CreateLabelAsync(GitHubPlace place, string name, string description,
        CancellationToken cancellationToken);

    public Task<bool> DescribeLabelAsync(GitHubPlace place, string name, string description,
        CancellationToken cancellationToken);

    public Task<bool> AddLabelAsync(GitHubPlace place, int number, string name, CancellationToken cancellationToken);

    /// <summary>Takes the label off the PR; true also when it isn't on it (a 404).</summary>
    public Task<bool> RemoveLabelAsync(GitHubPlace place, int number, string name, CancellationToken cancellationToken);
}
