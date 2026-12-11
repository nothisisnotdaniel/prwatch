using System.Collections.Immutable;

namespace PRWatch.Tests;

/// <summary>The Limits panel (job 601, AC-2 to AC-4): <see cref="Limits.Build"/> on a hand-built status, ledger,
/// settings and update lock holder at a fixed now. Pure: no clock, no file, no host.</summary>
public sealed class LimitsTests
{
    private static readonly DateTimeOffset Now = FakeClock.DefaultNow;

    private static readonly DateTimeOffset Oldest = Now.AddDays(-6);

    /// <summary>The ledger of AC-1: 20 + 20 + 0.13 ended 6, 4 and 2 days ago (outside 5 h, started over 1 h
    /// ago).</summary>
    private static readonly LedgerEntry[] CostLedger =
        [Ended(Oldest, 20), Ended(Now.AddDays(-4), 20), Ended(Now.AddDays(-2), 0.13)];

    /// <summary>On, with a 7-day cost setting of 40 and every other brake setting at its default.</summary>
    private static readonly Settings On = new() { Enabled = true, BrakeSevenDayUsd = 40 };

    private static readonly Status Clear = new();

    // --- AC-2 -----------------------------------------------------------------------------------

    [Fact]
    public void SevenDayCost_Holding_IsTheHeadline_WithValueThresholdAndUntil()
    {
        LimitsView view = Limits.Build(Clear, CostLedger, On, null, Now);

        Assert.Equal(new LimitsHeadline
        {
            State = Limits.Brake,
            Reason = TokenBrake.SevenDayCost,
            Value = 40.13,
            Threshold = 40,
            Until = Oldest.AddDays(7),
        }, view.Headline);
        Assert.Equal(TokenBrake.Reasons, view.Brakes.Select(brake => brake.Reason));
        Assert.Equal([TokenBrake.SevenDayCost],
            view.Brakes.Where(brake => brake.Holding).Select(brake => brake.Reason));
        Assert.Empty(view.Blockers);
    }

    [Fact]
    public void NoHoldAndNoLock_IsReady_WithNoBlockers()
    {
        LimitsView view = Limits.Build(Clear, [], On, null, Now);

        Assert.Equal(new LimitsHeadline { State = Limits.Ready }, view.Headline);
        Assert.Equal(6, view.Brakes.Count);
        Assert.Empty(view.Blockers);
    }

    // --- AC-3 -----------------------------------------------------------------------------------

    [Fact]
    public void Off_BeatsAHoldingBrake()
    {
        LimitsView view = Limits.Build(Clear, CostLedger, On with { Enabled = false }, null, Now);

        Assert.Equal(new LimitsHeadline { State = Limits.Off }, view.Headline);
    }

    [Fact]
    public void NeedsLogin_BeatsABrake()
    {
        Status status = Clear with { Login = new LoginStatus { State = LoginStatus.NeedsLogin } };

        LimitsView view = Limits.Build(status, CostLedger, On, null, Now);

        Assert.Equal(new LimitsHeadline { State = Limits.NeedsLogin }, view.Headline);
    }

    [Theory]
    [InlineData(StatusError.ClaudeNotFound)]
    [InlineData(StatusError.ModelUnknown)]
    public void ClaudeNotFoundOrModelUnknown_BeatsABrake(string code)
    {
        Status status = Clear with { LastError = new StatusError(code, Now.AddMinutes(-1)) };

        LimitsView view = Limits.Build(status, CostLedger, On, null, Now);

        Assert.Equal(new LimitsHeadline { State = code }, view.Headline);
    }

    [Fact]
    public void OtherLastError_IsNoHeadline()
    {
        Status status = Clear with { LastError = new StatusError(StatusError.RunFailed, Now.AddMinutes(-1)) };

        LimitsView view = Limits.Build(status, [], On, null, Now);

        Assert.Equal(new LimitsHeadline { State = Limits.Ready }, view.Headline);
        Assert.Empty(view.Blockers);
    }

    [Fact]
    public void ABrake_BeatsTheUpdatersLock()
    {
        LimitsView view = Limits.Build(Clear, CostLedger, On, UpdateLock.Updater, Now);

        Assert.Equal(Limits.Brake, view.Headline.State);
        Assert.Equal(TokenBrake.SevenDayCost, view.Headline.Reason);
    }

    [Fact]
    public void TheUpdatersLock_WithoutABrake_IsUpdateLock()
    {
        LimitsView view = Limits.Build(Clear, [], On, UpdateLock.Updater, Now);

        Assert.Equal(new LimitsHeadline { State = Limits.UpdateLock }, view.Headline);
    }

    [Fact]
    public void ARunsLock_WithoutABrake_IsRunning()
    {
        LimitsView view = Limits.Build(Clear, [], On, UpdateLock.Run, Now);

        Assert.Equal(new LimitsHeadline { State = Limits.Running }, view.Headline);
    }

    [Fact]
    public void AnUnknownHolder_CountsAsNoLock()
    {
        LimitsView view = Limits.Build(Clear, [], On, "someone", Now);

        Assert.Equal(new LimitsHeadline { State = Limits.Ready }, view.Headline);
        Assert.Empty(view.Blockers);
    }

    // --- AC-4 -----------------------------------------------------------------------------------

    [Fact]
    public void Blockers_ListEverythingThatApplies_InOrder()
    {
        Status status = Clear with
        {
            Login = new LoginStatus { State = LoginStatus.NeedsLogin },
            LastError = new StatusError(StatusError.ClaudeNotFound, Now),
            RootErrors = ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal,
            [
                KeyValuePair.Create(RootKinds.Game, new StatusError(StatusError.PollTimeout, Now)),
            ]),
            Skipped =
            [
                new SkipStatus { Root = RootKinds.Claude, Project = "Times", Reason = SkipStatus.JobActive },
                new SkipStatus { Root = RootKinds.Claude, Project = "Alpha", Reason = SkipStatus.GhMissing },
                new SkipStatus { Root = RootKinds.Game, Project = "Kessa", Reason = SkipStatus.NoRemote },
            ],
        };

        LimitsView view = Limits.Build(status, [], On with { Enabled = false }, UpdateLock.Run, Now);

        Assert.Equal(
            [
                new LimitsBlocker { Code = Limits.Off },
                new LimitsBlocker { Code = Limits.NeedsLogin },
                new LimitsBlocker { Code = Limits.ClaudeNotFound },
                new LimitsBlocker { Code = Limits.UpdateLock, Reason = UpdateLock.Run },
                new LimitsBlocker { Code = Limits.RootError, Root = RootKinds.Game, Reason = StatusError.PollTimeout },
                new LimitsBlocker
                {
                    Code = Limits.Skipped,
                    Root = RootKinds.Claude,
                    Project = "Times",
                    Reason = SkipStatus.JobActive,
                },
                new LimitsBlocker
                {
                    Code = Limits.Skipped,
                    Root = RootKinds.Claude,
                    Project = "Alpha",
                    Reason = SkipStatus.GhMissing,
                },
                new LimitsBlocker
                {
                    Code = Limits.Skipped,
                    Root = RootKinds.Game,
                    Project = "Kessa",
                    Reason = SkipStatus.NoRemote,
                },
            ],
            view.Blockers);
    }

    [Fact]
    public void Blockers_NameTheUpdatersLock()
    {
        LimitsView view = Limits.Build(Clear, [], On, UpdateLock.Updater, Now);

        Assert.Equal([new LimitsBlocker { Code = Limits.UpdateLock, Reason = UpdateLock.Updater }], view.Blockers);
    }

    [Fact]
    public void Blockers_AreEmpty_WhenNothingApplies_EvenWhileABrakeHolds()
    {
        Assert.Empty(Limits.Build(Clear, CostLedger, On, null, Now).Blockers);
    }

    private static LedgerEntry Ended(DateTimeOffset at, double cost)
    {
        return new LedgerEntry { StartedAt = at.AddMinutes(-10), EndedAt = at, CostUsd = cost };
    }
}
