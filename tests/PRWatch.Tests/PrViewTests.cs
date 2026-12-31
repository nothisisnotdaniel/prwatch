using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>The PR list view (job 426): <c>GET /api/prs</c> with its order, fields, runs and taps, and
/// <see cref="PrActions.For"/>. Each test writes its own <c>status.json</c> in its own temp folder.</summary>
public sealed class PrViewTests
{
    private const string Route = "/api/prs";

    private const string HeadA = WatcherRig.ShaA;

    private const string HeadB = WatcherRig.ShaB;

    private static readonly DateTimeOffset Now = FakeClock.DefaultNow;

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_WithoutToken_Is401()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(Route);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_OnAFreshHost_IsAnEmptyList_NoStore()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = await Start(factory);

        using HttpResponseMessage response = await client.GetAsync(Route);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("{\"prs\":[],\"faceId\":false,\"settingsFaceId\":false}", await response.Content.ReadAsStringAsync());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_ListsThePrsByProjectThenNumber_WithEveryField_AndOnlyTheirOwnRuns()
    {
        using PrWatchFactory factory = new();
        Status status = new()
        {
            LastPoll = Now,
            Prs =
            [
                Pr("Beta", 3, trusted: false),
                Pr("Alpha", 12, round: new RoundStatus
                {
                    K = 2, HeadSha = HeadA, Current = true, Clean = true, Tests = "pass", Mergeable = true, Commented = true,
                }) with { Stage = "review" },
                Pr("Alpha", 2, trusted: false) with { Request = "review" },
            ],
            Runs = ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, new Dictionary<string, RunStatus>
            {
                ["claude/Alpha-12"] = new()
                {
                    HeadSha = HeadA,
                    StartedAt = Now.AddMinutes(-10),
                    EndedAt = Now.AddMinutes(-2),
                    ExitCode = 0,
                    Result = RunStatus.Ok,
                    CostUsd = 0.42,
                    IsError = false,
                },
                ["claude/Gamma-9"] = new() { Result = RunStatus.Error },
                ["bad key"] = new() { Result = RunStatus.Error },
                ["x-0"] = new() { Result = RunStatus.Error },
            }),
        };
        WriteStatus(factory, status);
        using HttpClient client = await Start(factory);

        string body = await client.GetStringAsync(Route);

        Assert.DoesNotContain("Gamma", body, StringComparison.Ordinal);
        Assert.DoesNotContain("bad key", body, StringComparison.Ordinal);
        Assert.DoesNotContain("x-0", body, StringComparison.Ordinal);
        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement[] prs = [.. document.RootElement.GetProperty("prs").EnumerateArray()];
        Assert.Equal(["Alpha-2", "Alpha-12", "Beta-3"], prs.Select(pr =>
            pr.GetProperty("project").GetString() + "-" + pr.GetProperty("number").GetInt32()));
        Assert.Equal(
            "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":12,\"title\":\"Title 12\",\"author\":\"someone\","
            + "\"url\":\"https://github.com/owner/repo/pull/12\",\"trusted\":true,\"headSha\":\"" + HeadA + "\","
            + "\"stage\":\"review\",\"request\":null,\"requestUnused\":false,\"requestExpired\":null,\"waiting\":null,\"waitingOn\":null,"
            + "\"baseRefused\":false,\"job\":null,\"release\":false,\"rework\":null,"
            + "\"round\":{\"k\":2,\"current\":true,\"clean\":true,\"tests\":\"pass\",\"mergeable\":true,\"nitsOnly\":false,"
            + "\"lowNitsOnly\":false,\"nits\":null,\"reuse\":null},"
            + "\"run\":{\"startedAt\":\"2026-11-26T09:50:00.000Z\",\"endedAt\":\"2026-11-26T09:58:00.000Z\","
            + "\"result\":\"ok\",\"costUsd\":0.42,\"current\":true,\"failed\":false,\"retried\":false,"
            + "\"willRetry\":false,\"reason\":null},\"mergesAlone\":false,\"actions\":[\"merge\",\"cancel\"],"
            + "\"brakeWait\":null}",
            prs[1].GetRawText());
        Assert.Equal(
            "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":2,\"title\":\"Title 2\",\"author\":\"someone\","
            + "\"url\":\"https://github.com/owner/repo/pull/2\",\"trusted\":false,\"headSha\":\"" + HeadA + "\","
            + "\"stage\":null,\"request\":\"review\",\"requestUnused\":false,\"requestExpired\":null,\"waiting\":null,\"waitingOn\":null,"
            + "\"baseRefused\":false,\"job\":null,\"release\":false,\"rework\":null,"
            + "\"round\":null,\"run\":null,\"mergesAlone\":false,\"actions\":[],\"brakeWait\":null}",
            prs[0].GetRawText());
        Assert.Equal("[\"consent\"]", prs[2].GetProperty("actions").GetRawText());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void View_DropsARunKeyThatIsNoRunKey_EvenWhenTheStoreHoldsIt()
    {
        // The store's loader drops such keys already; the view checks again on its own.
        Status status = new()
        {
            Prs = [Pr("Alpha", 1)],
            Runs = ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, new Dictionary<string, RunStatus>
            {
                ["bad key"] = new() { Result = RunStatus.Error },
                ["x-0"] = new() { Result = RunStatus.Error },
                ["claude/Alpha-2"] = new() { Result = RunStatus.Error },
            }),
        };

        JsonObject view = PrsView.Build(status, new Settings());

        JsonNode pr = Assert.Single(view["prs"]!.AsArray())!;
        Assert.Null(pr["run"]);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_HidesMergeOfATrustedCleanRound_WhileAutoMergeTrustedIsOn()
    {
        using PrWatchFactory factory = new();
        File.WriteAllText(Path.Combine(factory.CreateDataFolder(), SettingsStore.FileName),
            "{\"roots\":{\"claude\":{\"autoMergeTrusted\":true}}}");
        WriteStatus(factory, new Status
        {
            Prs = [Pr("Alpha", 1, round: new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true })],
        });
        using HttpClient client = await Start(factory);

        using JsonDocument document = JsonDocument.Parse(await client.GetStringAsync(Route));

        JsonElement pr = Assert.Single(document.RootElement.GetProperty("prs").EnumerateArray());
        Assert.Equal("[]", pr.GetProperty("actions").GetRawText());
    }

    // trusted, request, round (none | current-clean | current-dirty | old | current-clean-notests | current-clean-none), stage,
    // autoMergeTrusted → expected taps
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(false, null, "none", null, false, "consent")]
    [InlineData(false, null, "old", null, false, "consent")]
    [InlineData(false, null, "current-clean-notests", null, false, "consent")]
    [InlineData(false, null, "current-clean-none", null, true, "merge")]
    [InlineData(false, null, "current-clean", null, false, "merge")]
    [InlineData(false, null, "current-clean", null, true, "merge")]
    [InlineData(false, null, "current-dirty", null, false, "")]
    [InlineData(false, null, "current-dirty", "review", false, "cancel")]
    [InlineData(false, null, "none", "review", false, "consent,cancel")]
    [InlineData(false, "review", "none", "review", false, "")]
    [InlineData(false, "merge", "current-clean", null, false, "")]
    [InlineData(false, "cancel", "old", "review", false, "")]
    [InlineData(true, null, "none", null, false, "review")]
    [InlineData(true, null, "old", null, false, "review")]
    [InlineData(true, null, "current-clean-notests", null, false, "")]
    [InlineData(true, null, "current-clean-none", null, false, "merge")]
    [InlineData(true, null, "current-clean-none", null, true, "")]
    [InlineData(true, null, "current-clean", null, false, "merge")]
    [InlineData(true, null, "current-clean", null, true, "")]
    [InlineData(true, null, "current-clean", "review", true, "cancel")]
    [InlineData(true, null, "current-dirty", "merged", false, "review")]
    [InlineData(true, null, "old", "closed", false, "review")]
    [InlineData(true, null, "old", "review", false, "review,cancel")]
    [InlineData(true, "review", "current-clean", "review", false, "")]
    public void For_GivesTheTapsThatApply(bool trusted, string? request, string round, string? stage,
        bool autoMergeTrusted, string expected)
    {
        RoundStatus? rounds = round switch
        {
            "none" => null,
            "current-clean" => new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Tests = "pass", Commented = true },
            "current-dirty" => new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = false, Tests = "fail", Commented = true },
            "current-clean-notests" => new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true },
            "current-clean-none" => new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Tests = "none", Commented = true },
            _ => new RoundStatus { K = 1, HeadSha = HeadB, Current = false, Clean = true, Tests = "pass" },
        };
        PrStatus pr = Pr("Alpha", 1, trusted, rounds) with { Request = request, Stage = stage };

        IReadOnlyList<string> actions = PrActions.For(pr, new Settings { Roots = new() { Claude = new() { AutoMergeTrusted = autoMergeTrusted } } });

        Assert.Equal(expected, string.Join(",", actions));
        Assert.All(actions, action => Assert.Contains(action, PrActions.All));
    }

    // --- job 449: a request a run already used ----------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(false, "review", "none", "review", false)]
    [InlineData(false, "merge", "current-clean", null, false)]
    [InlineData(false, "cancel", "old", "review", false)]
    [InlineData(false, "review", "current-clean-notests", null, false)]
    [InlineData(true, "review", "current-clean", "review", false)]
    [InlineData(true, "merge", "current-clean", null, true)]
    [InlineData(true, "review", "old", null, false)]
    public void For_AnUnusedRequest_GivesTheTapsOfThePrWithoutARequest(bool trusted, string request, string round,
        string? stage, bool autoMergeTrusted)
    {
        RoundStatus? rounds = round switch
        {
            "none" => null,
            "current-clean" => new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Tests = "pass", Commented = true },
            "current-clean-notests" => new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true },
            _ => new RoundStatus { K = 1, HeadSha = HeadB, Current = false, Clean = true, Tests = "pass" },
        };
        PrStatus plain = Pr("Alpha", 1, trusted, rounds) with { Stage = stage };
        Settings settings = new() { Roots = new() { Claude = new() { AutoMergeTrusted = autoMergeTrusted } } };

        IReadOnlyList<string> waiting = PrActions.For(plain with { Request = request }, settings);
        IReadOnlyList<string> unused = PrActions.For(plain with { Request = request, RequestUnused = true }, settings);

        Assert.Empty(waiting);
        Assert.Equal(PrActions.For(plain, settings), unused);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_ShowsRequestUnused_AndTheTapsOfAnUnusedRequest()
    {
        using PrWatchFactory factory = new();
        Status status = new()
        {
            LastPoll = Now,
            Prs =
            [
                Pr("Alpha", 1, trusted: false) with { Request = "review", RequestUnused = true },
                Pr("Alpha", 2, trusted: false) with { Request = "review" },
            ],
        };
        WriteStatus(factory, status);
        using HttpClient client = await Start(factory);

        using JsonDocument document = JsonDocument.Parse(await client.GetStringAsync(Route));
        using JsonDocument full = JsonDocument.Parse(await client.GetStringAsync("/api/status"));

        JsonElement[] prs = [.. document.RootElement.GetProperty("prs").EnumerateArray()];
        Assert.True(prs[0].GetProperty("requestUnused").GetBoolean());
        Assert.Equal("[\"consent\"]", prs[0].GetProperty("actions").GetRawText());
        Assert.False(prs[1].GetProperty("requestUnused").GetBoolean());
        Assert.Equal("[]", prs[1].GetProperty("actions").GetRawText());
        JsonElement[] stored = [.. full.RootElement.GetProperty("prs").EnumerateArray()];
        Assert.Equal([true, false], stored.Select(pr => pr.GetProperty("requestUnused").GetBoolean()));
    }

    // --- job 497: a PR that waits for its repository ------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("unreachable")]
    [InlineData("timeout")]
    [InlineData("login_check_failed")]
    [InlineData("from-a-newer-version")]
    public async Task Get_ShowsWaiting_AndTheSameTaps(string waiting)
    {
        using PrWatchFactory factory = new();
        PrStatus plain = Pr("Alpha", 1, trusted: false) with { Stage = "review" };
        WriteStatus(factory, new Status { LastPoll = Now, Prs = [plain with { Waiting = waiting }, Pr("Alpha", 2, trusted: false) with { Stage = "review" }] });
        using HttpClient client = await Start(factory);

        using JsonDocument document = JsonDocument.Parse(await client.GetStringAsync(Route));

        JsonElement[] prs = [.. document.RootElement.GetProperty("prs").EnumerateArray()];
        Assert.Equal(waiting, prs[0].GetProperty("waiting").GetString());
        Assert.Equal("[\"consent\",\"cancel\"]", prs[0].GetProperty("actions").GetRawText());
        Assert.Equal(JsonValueKind.Null, prs[1].GetProperty("waiting").ValueKind);
        Assert.Equal("[\"consent\",\"cancel\"]", prs[1].GetProperty("actions").GetRawText());
    }

    /// <summary>Job 1078: the name of the other machine comes from GitHub, so only a plain name reaches the page.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("my pi", "my pi")]
    [InlineData("<b>pi</b>", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void PrsView_ShowsTheOtherMachine_OnlyByAPlainName(string? name, string? expected)
    {
        PrStatus pr = Pr("Alpha", 1) with { Waiting = PrWaiting.Tagged, WaitingOn = name };

        JsonNode view = PrsView.Build(new Status { Prs = [pr] }, new Settings())["prs"]![0]!;

        Assert.Equal("tagged", (string?)view["waiting"]);
        Assert.Equal(expected, (string?)view["waitingOn"]);
    }

    // --- job 504: failed runs, Review again, refused bases --------------------------------------

    // trusted, finished, request, unused, running (null: no run), refused, stage → expected taps
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(true, false, null, false, null, false, null, "review")]
    [InlineData(true, false, null, false, false, false, null, "review")]
    [InlineData(true, false, null, false, false, false, "review", "review,cancel")]
    [InlineData(true, false, null, false, true, false, null, "")]
    [InlineData(true, false, null, false, true, false, "review", "cancel")]
    [InlineData(true, false, "review", false, false, false, "review", "")]
    [InlineData(true, false, "review", true, false, false, "review", "review,cancel")]
    [InlineData(true, true, null, false, false, false, "review", "cancel")]
    [InlineData(false, false, null, false, false, false, null, "consent")]
    [InlineData(false, true, null, false, false, false, null, "")]
    [InlineData(true, false, null, false, null, true, null, "")]
    [InlineData(true, false, null, false, null, true, "review", "cancel")]
    [InlineData(true, false, "review", false, null, true, "review", "cancel")]
    [InlineData(true, false, "merge", false, null, true, "review", "cancel")]
    [InlineData(true, false, "cancel", false, null, true, "review", "")]
    [InlineData(true, false, "cancel", true, null, true, "review", "cancel")]
    [InlineData(false, false, null, false, null, true, null, "")]
    [InlineData(false, false, null, false, null, true, "review", "cancel")]
    public void For_OffersReview_AndOnlyCancelForARefusedBase(bool trusted, bool finished, string? request, bool unused,
        bool? running, bool refused, string? stage, string expected)
    {
        RoundStatus? round = finished || !trusted
            ? new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = false, Commented = finished, Tests = finished ? "pass" : null }
            : null;
        PrStatus pr = Pr("Alpha", 1, trusted, round) with
        {
            Request = request, RequestUnused = unused, BaseRefused = refused, Stage = stage,
        };
        RunStatus? run = running is { } going
            ? new RunStatus { HeadSha = HeadA, StartedAt = Now, EndedAt = going ? null : Now }
            : null;

        Assert.Equal(expected, string.Join(",", PrActions.For(pr, new Settings(), run)));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("failed", true, true, true, "why")]
    [InlineData("retried", true, false, true, "why")]
    [InlineData("untrusted", true, false, false, "why")]
    [InlineData("refused", true, false, true, "why")]
    [InlineData("auto-off", true, false, true, "why")]
    [InlineData("other-head", false, false, true, null)]
    [InlineData("finished", false, false, true, null)]
    [InlineData("not-judged", false, false, true, null)]
    public void View_ShowsFailedRetriedAndTheReason_OnlyWhileTheRunFailedForTheHead(string state, bool failed,
        bool willRetry, bool trusted, string? reason)
    {
        RoundStatus round = new() { K = 1, HeadSha = HeadA, Current = true, Clean = false, Commented = state == "finished" };
        Status status = new()
        {
            Prs = [Pr("Alpha", 1, trusted, round) with { BaseRefused = state == "refused" }],
            Runs = ImmutableSortedDictionary<string, RunStatus>.Empty.Add("claude/Alpha-1", new RunStatus
            {
                HeadSha = state == "other-head" ? HeadB : HeadA,
                StartedAt = Now,
                EndedAt = Now,
                Result = RunStatus.NoRound,
                Failed = state == "not-judged" ? null : true,
                Retried = state == "retried",
                Reason = "why",
            }),
        };

        JsonNode run = PrsView.Build(status, new Settings { Roots = new() { Claude = new() { AutoReviewTrusted = state != "auto-off" } } })["prs"]![0]!["run"]!;

        Assert.Equal(failed, (bool)run["failed"]!);
        Assert.Equal(willRetry, (bool)run["willRetry"]!);
        Assert.Equal(state == "retried", (bool)run["retried"]!);
        Assert.Equal(state != "other-head", (bool)run["current"]!);
        Assert.Equal(reason, (string?)run["reason"]);
    }

    // --- job 560: a release PR merges only on a tap ------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(true, true, true, "current-clean", "merge")]
    [InlineData(true, true, false, "current-clean", "merge")]
    [InlineData(true, false, true, "current-clean", "merge")]
    [InlineData(true, false, false, "current-clean", "merge")]
    [InlineData(true, true, true, "missing", "review")]
    [InlineData(true, true, true, "not-current", "review")]
    [InlineData(true, true, true, "not-clean", "")]
    [InlineData(true, false, true, "missing", "consent")]
    [InlineData(true, false, true, "not-current", "consent")]
    [InlineData(true, false, true, "not-clean", "")]
    [InlineData(false, true, true, "current-clean", "")]
    [InlineData(false, true, false, "current-clean", "merge")]
    [InlineData(false, false, true, "current-clean", "merge")]
    [InlineData(true, true, true, "current-clean-fail", "review")]
    [InlineData(true, true, false, "current-clean-fail", "review")]
    [InlineData(true, true, true, "current-clean-notests", "")]
    [InlineData(true, true, false, "current-clean-notests", "")]
    [InlineData(true, true, true, "current-clean-none", "merge")]
    [InlineData(true, true, false, "current-clean-none", "merge")]
    [InlineData(true, false, true, "current-clean-fail", "")]
    [InlineData(true, false, true, "current-clean-notests", "consent")]
    [InlineData(true, false, true, "current-clean-none", "merge")]
    public void For_ReleasePr_OffersMergeOnACurrentCleanRoundWithPassedTests(bool release, bool trusted, bool autoMerge,
        string round, string expected)
    {
        RoundStatus? status = round switch
        {
            "missing" => null,
            "not-current" => new RoundStatus
            {
                K = 1, HeadSha = HeadB, Current = false, Clean = true, Commented = true, Tests = "pass",
            },
            "not-clean" => new RoundStatus
            {
                K = 1, HeadSha = HeadA, Current = true, Clean = false, Commented = true, Tests = "pass",
            },
            "current-clean-fail" => new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true, Tests = "fail" },
            "current-clean-notests" => new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true },
            "current-clean-none" => new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true, Tests = "none" },
            _ => new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true, Tests = "pass" },
        };
        PrStatus pr = Pr("Alpha", 1, trusted, status) with { Release = release };

        Assert.Equal(expected, string.Join(",", PrActions.For(pr, new Settings { Roots = new() { Claude = new() { AutoMergeTrusted = autoMerge } } })));
    }

    /// <summary>Job 600: a <c>factory</c> release into <c>main</c> offers Merge on its current clean round whatever
    /// <c>autoMergeTrusted</c> says, as a project's release does.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void For_FactoryReleasePr_OffersMergeOnACurrentCleanRound()
    {
        RoundStatus round = new() { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true, Tests = "pass" };
        PrStatus pr = Pr("factory", 1, trusted: true, round) with { Release = true };

        foreach (bool autoMerge in new[] { true, false })
        {
            Settings settings = new() { Roots = new() { Claude = new() { AutoMergeTrusted = autoMerge } } };
            Assert.Equal("merge", string.Join(",", PrActions.For(pr, settings)));
        }
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(null, "")]
    [InlineData("review", "cancel")]
    public void For_RefusedReleasePr_GetsOnlyCancel(string? stage, string expected)
    {
        RoundStatus round = new() { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true, Tests = "pass" };
        PrStatus pr = Pr("Alpha", 1, trusted: true, round) with { Release = true, BaseRefused = true, Stage = stage };

        Assert.Equal(expected, string.Join(",", PrActions.For(pr, new Settings { Roots = new() { Claude = new() { AutoMergeTrusted = true } } })));
        Assert.Equal(expected, string.Join(",", PrActions.For(pr, new Settings())));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_ReleasePr_ShowsReleaseAndOffersMerge_WithAutoMergeOn()
    {
        using PrWatchFactory factory = new();
        RoundStatus round = new() { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true, Tests = "pass" };
        WriteStatus(factory, new Status
        {
            Prs = [Pr("Alpha", 1, trusted: true, round) with { Release = true }, Pr("Alpha", 2, trusted: true, round)],
        });
        File.WriteAllText(Path.Combine(factory.CreateDataFolder(), SettingsStore.FileName),
            "{\"roots\":{\"claude\":{\"autoMergeTrusted\":true}}}");
        using HttpClient client = await Start(factory);

        using JsonDocument document = JsonDocument.Parse(await client.GetStringAsync(Route));

        JsonElement[] prs = [.. document.RootElement.GetProperty("prs").EnumerateArray()];
        Assert.True(prs[0].GetProperty("release").GetBoolean());
        Assert.Equal("[\"merge\"]", prs[0].GetProperty("actions").GetRawText());
        Assert.False(prs[1].GetProperty("release").GetBoolean());
        Assert.Equal("[]", prs[1].GetProperty("actions").GetRawText());
    }

    // --- job 877: Merge is offered only on a tests verdict of pass or none ----------------------------

    // kind (clean | nits | release), tests verdict → merge offered
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("clean", "pass", true)]
    [InlineData("clean", "none", true)]
    [InlineData("clean", "fail", false)]
    [InlineData("clean", null, false)]
    [InlineData("clean", "PASS", false)]
    [InlineData("clean", "", false)]
    [InlineData("clean", "other", false)]
    [InlineData("nits", "pass", true)]
    [InlineData("nits", "none", true)]
    [InlineData("nits", "fail", false)]
    [InlineData("nits", null, false)]
    [InlineData("nits", "PASS", false)]
    [InlineData("nits", "", false)]
    [InlineData("nits", "other", false)]
    [InlineData("release", "pass", true)]
    [InlineData("release", "none", true)]
    [InlineData("release", "fail", false)]
    [InlineData("release", null, false)]
    [InlineData("release", "PASS", false)]
    [InlineData("release", "", false)]
    [InlineData("release", "other", false)]
    public void For_MergeOffer_NeedsPassOrNoneTests(string kind, string? tests, bool merge)
    {
        RoundStatus round = new() { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true, Tests = tests };
        if (kind == "nits")
        {
            round = round with { Clean = false, NitsOnly = true, Nits = 2 };
        }

        PrStatus pr = Pr("Alpha", 1, trusted: false, round) with { Release = kind == "release" };

        IReadOnlyList<string> actions = PrActions.For(pr, new Settings());

        Assert.Equal(merge, actions.Contains(PrActions.Merge));
        Assert.Equal(tests is null, actions.Contains(PrActions.Consent));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_OffersNoMergeOnACurrentCleanRoundWithoutATestsVerdict()
    {
        using PrWatchFactory factory = new();
        WriteStatus(factory, new Status
        {
            Prs = [Pr("Alpha", 1, trusted: false, round: new RoundStatus { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true })],
        });
        using HttpClient client = await Start(factory);

        using JsonDocument document = JsonDocument.Parse(await client.GetStringAsync(Route));

        JsonElement pr = Assert.Single(document.RootElement.GetProperty("prs").EnumerateArray());
        Assert.Equal("[\"consent\"]", pr.GetProperty("actions").GetRawText());
        Assert.Equal(JsonValueKind.Null, pr.GetProperty("round").GetProperty("tests").ValueKind);
    }

    // --- job 572: a nit-only round offers Merge, never auto-merge ---------------------------------------

    // trusted, autoMerge, round, request, unused, refused, stage → expected taps
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(false, false, "nits", null, false, false, null, "merge")]
    [InlineData(false, true, "nits", null, false, false, null, "merge")]
    [InlineData(true, false, "nits", null, false, false, null, "merge")]
    [InlineData(true, true, "nits", null, false, false, null, "merge")]
    [InlineData(true, true, "nits", null, false, false, "review", "merge,cancel")]
    [InlineData(false, false, "nits-no-tests", null, false, false, null, "consent")]
    [InlineData(true, true, "nits-not-current", null, false, false, null, "review")]
    [InlineData(false, true, "nits-not-current", null, false, false, null, "consent")]
    [InlineData(true, true, "problem", null, false, false, null, "")]
    [InlineData(false, false, "problem", null, false, false, null, "")]
    [InlineData(true, false, "nits-zero", null, false, false, null, "")]
    [InlineData(true, false, "nits-too-many", null, false, false, null, "")]
    [InlineData(true, false, "nits-unknown", null, false, false, null, "")]
    [InlineData(true, true, "clean", null, false, false, null, "")]
    [InlineData(true, false, "clean", null, false, false, null, "merge")]
    [InlineData(false, true, "clean", null, false, false, null, "merge")]
    [InlineData(true, true, "nits", null, false, true, null, "")]
    [InlineData(false, false, "nits", null, false, true, "review", "cancel")]
    [InlineData(true, true, "nits", "merge", false, false, null, "")]
    [InlineData(false, false, "nits", "review", false, false, "review", "")]
    [InlineData(true, true, "nits", "merge", true, false, null, "merge")]
    [InlineData(false, false, "nits", "review", true, false, "review", "merge,cancel")]
    public void For_NitOnlyRound_OffersMerge_ForEveryAuthor_OnlyWhenCurrent(bool trusted, bool autoMerge, string round,
        string? request, bool unused, bool refused, string? stage, string expected)
    {
        RoundStatus current = new()
        {
            K = 1, HeadSha = HeadA, Current = true, Clean = false, Commented = true, Tests = "pass", NitsOnly = true, Nits = 2,
        };
        RoundStatus status = round switch
        {
            "nits-no-tests" => current with { Tests = null },
            "nits-not-current" => current with { HeadSha = HeadB, Current = false },
            "problem" => current with { NitsOnly = false, Nits = 0 },
            "nits-zero" => current with { Nits = 0 },
            "nits-too-many" => current with { Nits = PrRules.MaxNits + 1 },
            "nits-unknown" => current with { Nits = null },
            "clean" => current with { Clean = true, NitsOnly = false, Nits = 0 },
            _ => current,
        };
        PrStatus pr = Pr("Alpha", 1, trusted, status) with
        {
            Request = request, RequestUnused = unused, BaseRefused = refused, Stage = stage,
        };

        Assert.Equal(expected, string.Join(",", PrActions.For(pr, new Settings { Roots = new() { Claude = new() { AutoMergeTrusted = autoMerge } } })));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void For_CurrentCommentedNitOnlyRound_AlwaysOffersMerge(bool trusted, bool release, bool autoMerge)
    {
        RoundStatus round = new()
        {
            K = 3, HeadSha = HeadA, Current = true, Clean = false, Commented = true, Tests = "pass", NitsOnly = true, Nits = 1,
        };
        PrStatus pr = Pr("Alpha", 1, trusted, round) with { Release = release };

        Assert.Contains(PrActions.Merge, PrActions.For(pr, new Settings { Roots = new() { Claude = new() { AutoMergeTrusted = autoMerge } } }));
        Assert.Equal(release, (bool)PrsView.Build(new Status { Prs = [pr] },
            new Settings { Roots = new() { Claude = new() { AutoMergeTrusted = autoMerge } } })["prs"]![0]!["release"]!);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Get_NitOnlyRound_ShowsNitsOnlyAndNits_AndOffersMerge_WithAutoMergeOn()
    {
        using PrWatchFactory factory = new();
        RoundStatus nits = new()
        {
            K = 1, HeadSha = HeadA, Current = true, Clean = false, Commented = true, Tests = "pass", NitsOnly = true, Nits = 3,
        };
        RoundStatus clean = new() { K = 1, HeadSha = HeadA, Current = true, Clean = true, Commented = true, Tests = "pass", Nits = 0 };
        WriteStatus(factory, new Status
        {
            Prs =
            [
                Pr("Alpha", 1, trusted: true, nits),
                Pr("Alpha", 2, trusted: true, clean),
                Pr("Alpha", 3, trusted: false, nits) with { Release = true },
            ],
        });
        File.WriteAllText(Path.Combine(factory.CreateDataFolder(), SettingsStore.FileName),
            "{\"roots\":{\"claude\":{\"autoMergeTrusted\":true}}}");
        using HttpClient client = await Start(factory);

        using JsonDocument document = JsonDocument.Parse(await client.GetStringAsync(Route));

        JsonElement[] prs = [.. document.RootElement.GetProperty("prs").EnumerateArray()];
        Assert.True(prs[0].GetProperty("round").GetProperty("nitsOnly").GetBoolean());
        Assert.Equal(3, prs[0].GetProperty("round").GetProperty("nits").GetInt32());
        Assert.Equal("[\"merge\"]", prs[0].GetProperty("actions").GetRawText());
        Assert.False(prs[1].GetProperty("round").GetProperty("nitsOnly").GetBoolean());
        Assert.Equal(0, prs[1].GetProperty("round").GetProperty("nits").GetInt32());
        Assert.Equal("[]", prs[1].GetProperty("actions").GetRawText());
        Assert.True(prs[2].GetProperty("round").GetProperty("nitsOnly").GetBoolean());
        Assert.Equal("[\"merge\"]", prs[2].GetProperty("actions").GetRawText());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void View_RoundWithoutNits_ShowsNitsOnlyFalse_AndNitsNull()
    {
        RoundStatus round = new() { K = 1, HeadSha = HeadA, Current = true, Clean = false, Commented = true, NitsOnly = true };

        JsonNode view = PrsView.Build(new Status { Prs = [Pr("Alpha", 1, round: round)] }, new Settings())["prs"]![0]!;

        Assert.False((bool)view["round"]!["nitsOnly"]!);
        Assert.Null(view["round"]!["nits"]);
        Assert.Equal("[]", view["actions"]!.ToJsonString());
    }

    // --- job 576: a low-nit round of a trusted claude PR merges on its own -------------------------------

    // kind, round, trusted, autoMerge, ci (true/false/null), release, current → mergesAlone, merge offered
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("claude", "low", true, true, "null", false, true, true, false)]
    [InlineData("claude", "low", true, true, "true", false, true, true, false)]
    [InlineData("claude", "nits", true, true, "null", false, true, false, true)]
    [InlineData("claude", "low", false, true, "null", false, true, false, true)]
    [InlineData("claude", "low", true, false, "null", false, true, false, true)]
    [InlineData("claude", "low", true, true, "false", false, true, false, true)]
    [InlineData("claude", "low", true, true, "null", true, true, false, true)]
    [InlineData("claude", "low", true, true, "null", false, false, false, false)]
    [InlineData("game", "low", true, true, "true", false, true, false, true)]
    [InlineData("game", "nits", true, true, "true", false, true, false, true)]
    [InlineData("claude", "problem", true, true, "null", false, true, false, false)]
    [InlineData("claude", "low-problem", true, true, "null", false, true, false, false)]
    [InlineData("claude", "low-failed", true, true, "null", false, true, false, false)]
    [InlineData("claude", "clean", true, true, "null", false, true, true, false)]
    [InlineData("claude", "clean", true, true, "true", false, true, true, false)]
    [InlineData("claude", "clean", true, true, "false", false, true, false, true)]
    [InlineData("claude", "clean", true, true, "null", true, true, false, true)]
    [InlineData("claude", "clean", false, true, "null", false, true, false, true)]
    [InlineData("claude", "clean", true, false, "null", false, true, false, true)]
    [InlineData("game", "clean", true, true, "true", false, true, true, false)]
    [InlineData("game", "clean", true, true, "false", false, true, false, true)]
    [InlineData("game", "clean", true, true, "null", false, true, false, true)]
    [InlineData("game", "clean", true, true, "true", true, true, false, true)]
    [InlineData("game", "clean", true, true, "true", false, false, false, false)]
    public void MergesAlone_AndTheMergeTap_FollowTheLowNitRule(string kind, string roundKind, bool trusted, bool autoMerge,
        string ci, bool release, bool current, bool mergesAlone, bool offersMerge)
    {
        RoundStatus low = new()
        {
            K = 1, HeadSha = HeadA, Current = true, Clean = false, Commented = true, Tests = "pass", NitsOnly = true, Nits = 2,
            LowNitsOnly = true,
        };
        RoundStatus round = roundKind switch
        {
            "nits" => low with { LowNitsOnly = false },
            "problem" => low with { NitsOnly = false, Nits = 0, LowNitsOnly = false },
            "low-problem" => low with { NitsOnly = false },
            "low-failed" => low with { NitsOnly = false, Tests = "fail" },
            "clean" => low with { Clean = true, NitsOnly = false, Nits = 0, LowNitsOnly = false },
            _ => low,
        };
        if (!current)
        {
            round = round with { HeadSha = HeadB, Current = false };
        }

        PrStatus pr = Pr("Alpha", 1, trusted, round) with
        {
            Root = kind,
            Release = release,
            Ci = ci switch { "true" => true, "false" => false, _ => null },
        };
        RootSettings root = new() { AutoMergeTrusted = autoMerge };
        Settings settings = new() { Roots = kind == RootKinds.Game ? new() { Game = root } : new() { Claude = root } };

        Assert.Equal(mergesAlone, PrRules.MergesAlone(pr, settings));
        Assert.Equal(offersMerge, PrActions.For(pr, settings).Contains(PrActions.Merge));
        JsonNode view = PrsView.Build(new Status { Prs = [pr] }, settings)["prs"]![0]!;
        Assert.Equal(mergesAlone, (bool)view["mergesAlone"]!);
        Assert.Equal(roundKind == "low", (bool)view["round"]!["lowNitsOnly"]!);
    }

    // --- job 574, AC-8: a game PR gets what a claude PR in the same state gets ----------------------

    public static TheoryData<string> GameStates => new() { "untrusted", "trusted", "clean-untrusted",
        "clean-trusted", "nits-only", "request", "waiting", "base-refused", "release" };

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [MemberData(nameof(GameStates))]
    public void PrsView_AGamePr_GetsTheTapsAndWaitingOfAClaudePrInTheSameState(string state)
    {
        RoundStatus clean = new()
        {
            K = 1, HeadSha = HeadA, Current = true, Clean = true, Tests = "pass", Mergeable = true, Commented = true,
        };
        PrStatus pr = state switch
        {
            "untrusted" => Pr("Kessa", 4, trusted: false),
            "trusted" => Pr("Kessa", 4),
            "clean-untrusted" => Pr("Kessa", 4, trusted: false, round: clean),
            "clean-trusted" => Pr("Kessa", 4, round: clean),
            "nits-only" => Pr("Kessa", 4, round: clean with { Clean = false, NitsOnly = true, Nits = 2 }),
            "request" => Pr("Kessa", 4, trusted: false) with { Request = "review" },
            "waiting" => Pr("Kessa", 4) with { Waiting = PrWaiting.Timeout },
            "base-refused" => Pr("Kessa", 4) with { BaseRefused = true },
            _ => Pr("Kessa", 4, round: clean) with { Release = true },
        };
        pr = pr with { Ci = true };
        Status status = new() { Prs = [pr with { Root = RootKinds.Game }, pr with { Root = RootKinds.Claude }] };
        Settings settings = new();

        JsonArray prs = PrsView.Build(status, settings)["prs"]!.AsArray();

        JsonObject claude = prs[0]!.AsObject();
        JsonObject game = prs[1]!.AsObject();
        Assert.Equal(("claude", "game"), (claude["root"]!.GetValue<string>(), game["root"]!.GetValue<string>()));
        Assert.Equal(claude["actions"]!.ToJsonString(), game["actions"]!.ToJsonString());
        Assert.Equal(claude["waiting"]?.ToJsonString(), game["waiting"]?.ToJsonString());
        Assert.NotEqual(PrWaiting.RootNotReady, game["waiting"]?.GetValue<string>());
    }

    // --- job 874: the brake hint (brakeWait) ---------------------------------------------------------------

    private static readonly DateTimeOffset BrakeUntil = new(2026, 11, 26, 11, 5, 0, TimeSpan.Zero);

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("review")]
    [InlineData("merge")]
    [InlineData("cancel")]
    public void BrakeWait_WhileTheBrakeHolds_NamesTheTapAndTheBrakeEnd(string request)
    {
        BrakeStatus brake = new() { Holding = true, Reason = TokenBrake.RunsPerHour, Until = BrakeUntil };

        JsonNode? wait = BrakeWaitOf(BrakeTapped(request), brake);

        Assert.Equal("{\"action\":\"" + request + "\",\"until\":\"2026-11-26T11:05:00.000Z\"}",
            wait!.ToJsonString());
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("review")]
    [InlineData("merge")]
    [InlineData("cancel")]
    public void BrakeWait_WithoutBrakeUntil_HasNoTime(string request)
    {
        BrakeStatus brake = new() { Holding = true, Reason = TokenBrake.RunsPerHour };

        JsonNode? wait = BrakeWaitOf(BrakeTapped(request), brake);

        Assert.Equal("{\"action\":\"" + request + "\",\"until\":null}", wait!.ToJsonString());
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("review")]
    [InlineData("merge")]
    [InlineData("cancel")]
    public void BrakeWait_IsGone_OnceTheBrakeLifts(string request)
    {
        Assert.Null(BrakeWaitOf(BrakeTapped(request), new BrakeStatus { Holding = false, Until = BrakeUntil }));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("review")]
    [InlineData("merge")]
    [InlineData("cancel")]
    public void BrakeWait_IsGone_OnceTheRunStarted(string request)
    {
        Status tapped = BrakeTapped(request);
        Status started = tapped with
        {
            Runs = tapped.Runs.SetItem("claude/Alpha-4", new RunStatus
            {
                HeadSha = HeadA, StartedAt = Now.AddMinutes(-5), Request = request,
            }),
        };

        Assert.Null(BrakeWaitOf(started, new BrakeStatus { Holding = true, Until = BrakeUntil }));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void BrakeWait_StaysForARunThatStartedBeforeTheTap()
    {
        Status tapped = BrakeTapped("merge");
        Status older = tapped with
        {
            Runs = tapped.Runs.SetItem("claude/Alpha-4", new RunStatus
            {
                HeadSha = HeadA, StartedAt = Now.AddMinutes(-20), EndedAt = Now.AddMinutes(-15), Request = "review",
            }),
        };

        Assert.NotNull(BrakeWaitOf(older, new BrakeStatus { Holding = true, Until = BrakeUntil }));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void BrakeWait_IsNull_WithoutARequest_OrForAnUnusedOrStaleOne()
    {
        BrakeStatus holding = new() { Holding = true, Until = BrakeUntil };
        Status tapped = BrakeTapped("review");

        Assert.Null(BrakeWaitOf(tapped with { Prs = [tapped.Prs[0] with { Request = null }] }, holding));
        Assert.Null(BrakeWaitOf(tapped with { Prs = [tapped.Prs[0] with { RequestUnused = true }] }, holding));
        Assert.Null(BrakeWaitOf(tapped with { Prs = [tapped.Prs[0] with { HeadSha = HeadB }] }, holding));
        Assert.Null(BrakeWaitOf(tapped with { Prs = [tapped.Prs[0] with { Request = "consent" }] }, holding));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("review", false)]
    [InlineData("merge", false)]
    [InlineData("cancel", true)]
    public void BrakeWait_OnABaseRefusedPr_OnlyForCancel(string request, bool shown)
    {
        Status tapped = BrakeTapped(request);
        Status refused = tapped with { Prs = [tapped.Prs[0] with { BaseRefused = true }] };

        JsonNode? wait = BrakeWaitOf(refused, new BrakeStatus { Holding = true, Until = BrakeUntil });

        Assert.Equal(shown, wait is not null);
    }

    /// <summary>A status with PR claude/Alpha-4 tapped <paramref name="request"/> for its head 10 min ago.</summary>
    private static Status BrakeTapped(string request)
    {
        return new Status
        {
            Prs = [Pr("Alpha", 4, trusted: false) with { Request = request }],
            Taps = ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, new Dictionary<string, TapStatus>
            {
                ["claude/Alpha-4"] = new() { Action = request, HeadSha = HeadA, At = Now.AddMinutes(-10) },
            }),
        };
    }

    private static JsonNode? BrakeWaitOf(Status status, BrakeStatus brake)
    {
        return PrsView.Build(status with { Brake = brake }, new Settings())["prs"]![0]!["brakeWait"];
    }

    private static PrStatus Pr(string project, int number, bool trusted = true, RoundStatus? round = null)
    {
        return new PrStatus
        {
            Project = project,
            Number = number,
            Title = "Title " + number,
            Author = "someone",
            Url = "https://github.com/owner/repo/pull/" + number,
            HeadSha = HeadA,
            HeadSeenAt = Now.AddHours(-1),
            Trusted = trusted,
            Round = round,
        };
    }

    private static void WriteStatus(PrWatchFactory factory, Status status)
    {
        File.WriteAllBytes(Path.Combine(factory.CreateDataFolder(), "status.json"),
            JsonSerializer.SerializeToUtf8Bytes(status, PrWatchJson.FileOptions));
    }

    private static async Task<HttpClient> Start(PrWatchFactory factory)
    {
        using (HttpClient anonymous = factory.CreateClient())
        {
            using HttpResponseMessage health = await anonymous.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        return factory.CreateTokenClient();
    }
}
