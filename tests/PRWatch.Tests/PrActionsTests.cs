using System.Net;
using System.Text.Json;

namespace PRWatch.Tests;

/// <summary>Job 1011: <see cref="PrActions.For"/> offers Review (labelled Review again) for a trusted PR whose
/// current head has a finished round with tests <c>fail</c>, and nothing new for <c>pass</c> or <c>none</c>.</summary>
public sealed class PrActionsTests
{
    private const string HeadA = WatcherRig.ShaA;

    private static readonly DateTimeOffset Now = FakeClock.DefaultNow;

    // clean, run (none | ended), stage → expected taps
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(true, "none", null, "review")]
    [InlineData(false, "none", null, "review")]
    [InlineData(true, "ended", null, "review")]
    [InlineData(false, "ended", null, "review")]
    [InlineData(true, "none", "review", "review,cancel")]
    [InlineData(false, "none", "review", "review,cancel")]
    [InlineData(true, "ended", "review", "review,cancel")]
    [InlineData(false, "ended", "review", "review,cancel")]
    public void For_TrustedFinishedFailRound_OffersReview(bool clean, string run, string? stage, string expected)
    {
        PrStatus pr = Pr(trusted: true, Round("fail", clean)) with { Stage = stage };

        IReadOnlyList<string> actions = PrActions.For(pr, SettingsOf(autoMergeTrusted: false), RunOf(run));

        Assert.Equal(expected, string.Join(",", actions));
        Assert.DoesNotContain(PrActions.Merge, actions);
    }

    // tests, clean, autoMergeTrusted → expected taps (as before job 1011)
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("pass", true, false, "merge")]
    [InlineData("pass", true, true, "")]
    [InlineData("pass", false, false, "")]
    [InlineData("pass", false, true, "")]
    [InlineData("none", true, false, "merge")]
    [InlineData("none", true, true, "")]
    [InlineData("none", false, false, "")]
    [InlineData("none", false, true, "")]
    public void For_TrustedFinishedPassOrNoneRound_OffersNothingNew(string tests, bool clean, bool autoMergeTrusted,
        string expected)
    {
        PrStatus pr = Pr(trusted: true, Round(tests, clean));

        IReadOnlyList<string> actions = PrActions.For(pr, SettingsOf(autoMergeTrusted), null);

        Assert.Equal(expected, string.Join(",", actions));
        Assert.DoesNotContain(PrActions.Review, actions);
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(true)]
    [InlineData(false)]
    public void For_FailRoundWithARunGoing_GivesOnlyCancel(bool clean)
    {
        PrStatus pr = Pr(trusted: true, Round("fail", clean)) with { Stage = "review" };

        IReadOnlyList<string> actions = PrActions.For(pr, SettingsOf(autoMergeTrusted: false), RunOf("going"));

        Assert.Equal("cancel", string.Join(",", actions));
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(true, null, "")]
    [InlineData(false, null, "")]
    [InlineData(true, "review", "cancel")]
    [InlineData(false, "review", "cancel")]
    public void For_UntrustedFailRound_GetsNoReview(bool clean, string? stage, string expected)
    {
        PrStatus pr = Pr(trusted: false, Round("fail", clean)) with { Stage = stage };

        IReadOnlyList<string> actions = PrActions.For(pr, SettingsOf(autoMergeTrusted: false), null);

        Assert.Equal(expected, string.Join(",", actions));
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("review", null)]
    [InlineData("review", "review")]
    [InlineData("merge", null)]
    [InlineData("cancel", "review")]
    public void For_FailRoundWithAWaitingRequest_GivesNoTap(string request, string? stage)
    {
        PrStatus pr = Pr(trusted: true, Round("fail", clean: true)) with { Request = request, Stage = stage };

        Assert.Empty(PrActions.For(pr, SettingsOf(autoMergeTrusted: false), null));
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(null, "")]
    [InlineData("review", "cancel")]
    public void For_FailRoundOnARefusedBase_GivesOnlyCancel(string? stage, string expected)
    {
        PrStatus pr = Pr(trusted: true, Round("fail", clean: true)) with { BaseRefused = true, Stage = stage };

        Assert.Equal(expected, string.Join(",", PrActions.For(pr, SettingsOf(autoMergeTrusted: false), null)));
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public void For_FailRoundOfARelease_OffersReviewAndNoMerge()
    {
        PrStatus pr = Pr(trusted: true, Round("fail", clean: true)) with { Release = true };

        Assert.Equal("review", string.Join(",", PrActions.For(pr, SettingsOf(autoMergeTrusted: false), null)));
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task Get_TrustedFinishedFailRound_ListsReviewOnACurrentRound()
    {
        using PrWatchFactory factory = new();
        Status status = new()
        {
            LastPoll = Now,
            Prs = [Pr(trusted: true, Round("fail", clean: false))],
        };
        File.WriteAllBytes(Path.Combine(factory.CreateDataFolder(), "status.json"),
            JsonSerializer.SerializeToUtf8Bytes(status, PrWatchJson.FileOptions));
        using (HttpClient anonymous = factory.CreateClient())
        {
            using HttpResponseMessage health = await anonymous.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        using HttpClient client = factory.CreateTokenClient();
        string body = await client.GetStringAsync("/api/prs");

        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement pr = Assert.Single(document.RootElement.GetProperty("prs").EnumerateArray());
        Assert.Equal("[\"review\"]", pr.GetProperty("actions").GetRawText());
        Assert.True(pr.GetProperty("round").GetProperty("current").GetBoolean());
    }

    private static RoundStatus Round(string tests, bool clean)
    {
        return new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = clean, Commented = true, Tests = tests };
    }

    private static RunStatus? RunOf(string run)
    {
        return run switch
        {
            "none" => null,
            "going" => new RunStatus { HeadSha = HeadA, StartedAt = Now.AddMinutes(-5) },
            _ => new RunStatus
            {
                HeadSha = HeadA,
                StartedAt = Now.AddMinutes(-10),
                EndedAt = Now.AddMinutes(-2),
                ExitCode = 0,
                Result = RunStatus.Ok,
            },
        };
    }

    private static Settings SettingsOf(bool autoMergeTrusted)
    {
        return new Settings { Roots = new() { Claude = new() { AutoMergeTrusted = autoMergeTrusted } } };
    }

    private static PrStatus Pr(bool trusted, RoundStatus round)
    {
        return new PrStatus
        {
            Project = "Alpha",
            Number = 1,
            Title = "Title 1",
            Author = "someone",
            Url = "https://github.com/owner/repo/pull/1",
            HeadSha = HeadA,
            HeadSeenAt = Now.AddHours(-1),
            Trusted = trusted,
            Round = round,
        };
    }
}
