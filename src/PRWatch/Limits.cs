namespace PRWatch;

/// <summary>What stops a review from starting right now, as the Limits panel shows it (<c>GET /api/limits</c>): a
/// headline, every brake reason (<see cref="TokenBrake.Each"/>) and every other blocker. Pure: it reads no clock and
/// no file. It holds only fixed codes, numbers, times and project names that <c>/api/status</c> already
/// serves.</summary>
internal static class Limits
{
    public const string Off = "off";

    public const string NeedsLogin = "needs_login";

    public const string ClaudeNotFound = "claude_not_found";

    public const string ModelUnknown = "model_unknown";

    public const string Brake = "brake";

    public const string UpdateLock = "update_lock";

    public const string Running = "running";

    public const string Ready = "ready";

    public const string RootError = "root_error";

    public const string Skipped = "skipped";

    /// <summary>The headline states, in the order that decides the headline (first match wins).</summary>
    public static readonly string[] States =
        [Off, NeedsLogin, ClaudeNotFound, ModelUnknown, Brake, UpdateLock, Running, Ready];

    /// <summary>The blocker codes, in the order they are listed.</summary>
    public static readonly string[] BlockerCodes =
        [Off, NeedsLogin, ClaudeNotFound, ModelUnknown, UpdateLock, RootError, Skipped];

    /// <summary>The panel at <paramref name="now"/>. The headline is the first that applies of: <c>off</c>
    /// (settings <c>enabled</c> false), <c>needs_login</c>, <c>claude_not_found</c> / <c>model_unknown</c> (the
    /// last error), <c>brake</c> (<see cref="TokenBrake.Evaluate"/> at now, with the value and threshold of its
    /// reason), <c>update_lock</c> (held by the updater), <c>running</c> (held by a run), else <c>ready</c>.
    /// The blockers list each of <c>off</c>, <c>needs_login</c>, <c>claude_not_found</c>, <c>model_unknown</c> and
    /// <c>update_lock</c> (holder in <c>reason</c>) that applies, then one <c>root_error</c> per root kind whose
    /// poll failed (poll code in <c>reason</c>) and one <c>skipped</c> per skipped project (its
    /// <see cref="SkipStatus"/> reason).</summary>
    public static LimitsView Build(Status status, IReadOnlyList<LedgerEntry> entries, Settings settings,
        string? updateLockHolder, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(settings);
        IReadOnlyList<BrakeEntry> brakes = TokenBrake.Each(status.PlanUsage, entries, settings, now);
        BrakeStatus brake = TokenBrake.Evaluate(status.PlanUsage, entries, settings, now);
        string? holder = UpdateLockHolder(updateLockHolder);
        string? runError = status.LastError?.Code is ClaudeNotFound or ModelUnknown ? status.LastError.Code : null;
        bool needsLogin = status.Login.State == LoginStatus.NeedsLogin;

        List<LimitsBlocker> blockers = [];
        if (!settings.Enabled)
        {
            blockers.Add(new LimitsBlocker { Code = Off });
        }

        if (needsLogin)
        {
            blockers.Add(new LimitsBlocker { Code = NeedsLogin });
        }

        if (runError is not null)
        {
            blockers.Add(new LimitsBlocker { Code = runError });
        }

        if (holder is not null)
        {
            blockers.Add(new LimitsBlocker { Code = UpdateLock, Reason = holder });
        }

        foreach (KeyValuePair<string, StatusError> error in status.RootErrors)
        {
            if (RootKinds.IsKind(error.Key)
                && StatusError.PollCodes.Contains(error.Value.Code, StringComparer.Ordinal))
            {
                blockers.Add(new LimitsBlocker { Code = RootError, Root = error.Key, Reason = error.Value.Code });
            }
        }

        foreach (SkipStatus skip in status.Skipped)
        {
            if (SkipStatus.Reasons.Contains(skip.Reason, StringComparer.Ordinal))
            {
                blockers.Add(new LimitsBlocker
                {
                    Code = Skipped,
                    Root = skip.Root,
                    Project = skip.Project,
                    Reason = skip.Reason,
                });
            }
        }

        LimitsHeadline headline;
        if (!settings.Enabled)
        {
            headline = new LimitsHeadline { State = Off };
        }
        else if (needsLogin)
        {
            headline = new LimitsHeadline { State = NeedsLogin };
        }
        else if (runError is not null)
        {
            headline = new LimitsHeadline { State = runError };
        }
        else if (brake.Holding)
        {
            BrakeEntry? entry = brakes.FirstOrDefault(item => item.Reason == brake.Reason);
            headline = new LimitsHeadline
            {
                State = Brake,
                Reason = brake.Reason,
                Value = entry?.Value,
                Threshold = entry?.Threshold,
                Until = brake.Until,
            };
        }
        else if (holder == PRWatch.UpdateLock.Updater)
        {
            headline = new LimitsHeadline { State = UpdateLock };
        }
        else if (holder == PRWatch.UpdateLock.Run)
        {
            headline = new LimitsHeadline { State = Running };
        }
        else
        {
            headline = new LimitsHeadline { State = Ready };
        }

        return new LimitsView { Headline = headline, Brakes = brakes, Blockers = blockers };
    }

    /// <summary>The holder when it is one of <see cref="PRWatch.UpdateLock.Holders"/>, else <c>null</c>.</summary>
    private static string? UpdateLockHolder(string? holder)
    {
        return holder is not null && PRWatch.UpdateLock.Holders.Contains(holder, StringComparer.Ordinal)
            ? holder
            : null;
    }
}

/// <summary>The Limits panel: the headline, the six brake reasons and the blockers.</summary>
internal sealed record LimitsView
{
    public required LimitsHeadline Headline { get; init; }

    public required IReadOnlyList<BrakeEntry> Brakes { get; init; }

    public required IReadOnlyList<LimitsBlocker> Blockers { get; init; }
}

/// <summary>The main reason nothing moves (<see cref="Limits.States"/>); for <c>brake</c> also its reason, value,
/// threshold and until when.</summary>
internal sealed record LimitsHeadline
{
    public required string State { get; init; }

    public string? Reason { get; init; }

    public double? Value { get; init; }

    public double? Threshold { get; init; }

    public DateTimeOffset? Until { get; init; }
}

/// <summary>One thing that stops a review (<see cref="Limits.BlockerCodes"/>): the root kind and project it is for,
/// if any, and its fixed sub-code (<c>reason</c>: the lock's holder, the poll code or the skip reason).</summary>
internal sealed record LimitsBlocker
{
    public required string Code { get; init; }

    public string? Root { get; init; }

    public string? Project { get; init; }

    public string? Reason { get; init; }
}
