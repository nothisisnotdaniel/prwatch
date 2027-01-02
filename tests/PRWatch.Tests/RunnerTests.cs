using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace PRWatch.Tests;

/// <summary>The headless claude runner (backlog item 4, AC-3 to AC-10). Each test has its own temp folder, test
/// factory root, fake <c>job.py</c>, <see cref="FakeClock"/> and <see cref="FakeClaude"/>; nothing runs a real
/// <c>claude</c>, <c>gh</c> or <c>git</c>, and every wait is for a named state within
/// <see cref="WatcherRig.Bound"/>.</summary>
public sealed class RunnerTests
{
    private const string Sha = WatcherRig.ShaA;

    private const string Secret = "CLAUDE_CODE_OAUTH_TOKEN";

    // Variables that /usr/bin/python3 on macOS (the Command Line Tools shim) adds itself.
    private static readonly string[] InterpreterVariables =
        ["SDKROOT", "LC_CTYPE", "__CF_USER_TEXT_ENCODING", "CPATH", "LIBRARY_PATH", "MANPATH"];

    private static readonly ReviewPick Alpha1 = new("claude", "Alpha", 1, Sha, true, null);

    // --- AC-3: the process -----------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(null, "sonnet", false)]
    [InlineData("cheap", "haiku", false)]
    [InlineData(null, "sonnet", true)]
    public async Task Start_RunsTheResolvedClaude_WithTheArgvCwdStdinAndOnlyTheFixedEnvironment(string? mode,
        string model, bool autoMerge)
    {
        Dictionary<string, string> variables = new(StringComparer.Ordinal)
        {
            ["HOME"] = "/h-test",
            ["USER"] = "u-test",
            ["TMPDIR"] = "/t-test",
            [Secret] = "do-not-pass",
            ["PRWATCH_TEST_SECRET"] = "do-not-pass",
            ["SSH_AUTH_SOCK"] = "do-not-pass",
            ["GH_TOKEN"] = "do-not-pass",
            ["GITHUB_TOKEN"] = "do-not-pass",
            ["GIT_SSH_COMMAND"] = "do-not-pass",
        };
        using Rig rig = new(readVariable: name => variables.TryGetValue(name, out string? value) ? value : null);
        if (mode is not null)
        {
            rig.Watch.Change("{\"roots\":{\"claude\":{\"reviewerMode\":\"" + mode + "\"}}}");
        }

        rig.Watch.Change("{\"maxBudgetUsd\":0.5}");
        rig.Watch.Change("{\"roots\":{\"claude\":{\"autoMergeTrusted\":" + (autoMerge ? "true" : "false") + "}}}");
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1));

        await rig.WaitForEnd("claude/Alpha-1");
        JsonElement call = Assert.Single(rig.Calls());
        string prs = Path.Combine(rig.Watch.Folder, "root-factory-prs");
        string[] argv = [.. call.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!)];
        Assert.Equal(ClaudeArgs.Argv(rig.Claude, "Alpha", 1, model, 0.5, prs), argv);
        Assert.Equal(rig.Claude, argv[0]);
        Assert.Equal(model, argv[4]);
        Assert.Equal("0.5", argv[14]);
        Assert.Equal(prs, argv[18]);
        Assert.Equal(Path.GetFullPath(Real(rig.Watch.Root)), Real(call.GetProperty("cwd").GetString()!));
        Assert.Equal("", call.GetProperty("stdin").GetString());

        JsonElement env = call.GetProperty("env");
        Assert.Equal("/h-test", env.GetProperty("HOME").GetString());
        Assert.Equal("u-test", env.GetProperty("USER").GetString());
        Assert.Equal("/t-test", env.GetProperty("TMPDIR").GetString());
        Assert.Equal(prs, env.GetProperty("FACTORY_PRS_DIR").GetString());
        Assert.Equal("1", env.GetProperty("FACTORY_PR_HEADLESS").GetString());
        Assert.Equal(PollRunner.FixedPath, env.GetProperty("PATH").GetString());
        Dictionary<string, string> expected = new(FakeGit.ExpectedVariables(rig.Gh))
        {
            ["HOME"] = "/h-test",
            ["USER"] = "u-test",
            ["TMPDIR"] = "/t-test",
            ["PATH"] = PollRunner.FixedPath,
            ["FACTORY_PRS_DIR"] = prs,
            ["FACTORY_PR_HEADLESS"] = "1",
        };
        if (autoMerge)
        {
            expected["FACTORY_PR_AUTOMERGE"] = "1";
        }

        FakeGit.AssertEnvironment(env, expected);
        Assert.False(env.TryGetProperty(Secret, out _));
        Assert.False(env.TryGetProperty("PRWATCH_TEST_SECRET", out _));
        Assert.False(Directory.Exists(prs));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("HOME", "")]
    [InlineData("HOME", null)]
    [InlineData("USER", "")]
    [InlineData("USER", null)]
    [InlineData("TMPDIR", "")]
    [InlineData("TMPDIR", null)]
    public async Task Start_WithAReaderThatReturnsNothing_PassesNoHomeOrUser_AndTheTempPathAsTmpdir(string underTest, string? emptyValue)
    {
        string? otherValue = emptyValue == null ? "" : null;
        using Rig rig = new(readVariable: name => name == underTest ? emptyValue : otherValue);
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1));

        await rig.WaitForEnd("claude/Alpha-1");
        JsonElement env = Assert.Single(rig.Calls()).GetProperty("env");
        Assert.False(env.TryGetProperty("HOME", out _));
        Assert.False(env.TryGetProperty("USER", out _));
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), env.GetProperty("TMPDIR").GetString());
        Assert.Equal(Path.Combine(rig.Watch.Folder, "root-factory-prs"), env.GetProperty("FACTORY_PRS_DIR").GetString());
        Assert.Equal("1", env.GetProperty("FACTORY_PR_HEADLESS").GetString());
        Assert.Equal(PollRunner.FixedPath, env.GetProperty("PATH").GetString());
        AssertOnlyTheFixedEnvironment(env);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_WithoutAReader_PassesOnTheProcessHome()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1));

        await rig.WaitForEnd("claude/Alpha-1");
        JsonElement env = Assert.Single(rig.Calls()).GetProperty("env");
        if (Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home)
        {
            Assert.Equal(home, env.GetProperty("HOME").GetString());
        }

        Assert.Equal(PollRunner.FixedPath, env.GetProperty("PATH").GetString());
        AssertOnlyTheFixedEnvironment(env);
    }

    /// <summary>Asserts that <paramref name="env"/> holds only the fixed allow-list and the python3 shim's own
    /// variables.</summary>
    private static double BudgetOf(string[] argv)
    {
        return double.Parse(argv[14], CultureInfo.InvariantCulture);
    }

    private static void AssertOnlyTheFixedEnvironment(JsonElement env)
    {
        string[] allowed =
            ["HOME", "USER", "TMPDIR", "FACTORY_PRS_DIR", "FACTORY_PR_HEADLESS", "FACTORY_PR_AUTOMERGE", "PATH"];
        foreach (JsonProperty property in env.EnumerateObject())
        {
            Assert.True(allowed.Contains(property.Name) || FakeGit.ExpectedVariables("").ContainsKey(property.Name)
                || InterpreterVariables.Contains(property.Name),
                "passed on: " + property.Name);
        }
    }

    // --- job 556: FACTORY_PR_AUTOMERGE follows the autoMergeTrusted setting ---------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_PassesAutoMerge_OnlyWhileTheSettingIsOn(bool autoMerge)
    {
        using Rig rig = new();
        if (autoMerge)
        {
            rig.Watch.Change("{\"roots\":{\"claude\":{\"autoMergeTrusted\":true}}}");
        }

        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1));

        await rig.WaitForEnd("claude/Alpha-1");
        JsonElement env = Assert.Single(rig.Calls()).GetProperty("env");
        if (autoMerge)
        {
            Assert.Equal("1", env.GetProperty(ClaudeReviewRunner.AutoMergeVariable).GetString());
        }
        else
        {
            Assert.False(env.TryGetProperty(ClaudeReviewRunner.AutoMergeVariable, out _));
        }

        AssertOnlyTheFixedEnvironment(env);
    }

    /// <summary>Job 1118, AC-14: merging on its own needs no Face ID, neither with a registered device nor with a
    /// separate page and none.</summary>
    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("a device")]
    [InlineData("a separate page")]
    public async Task Start_WithAutoMergeOn_PassesAutoMerge_WithoutFaceId(string setup)
    {
        using Rig rig = new();
        FaceIdSetup.Make(rig.Watch, setup);
        rig.Watch.Change("{\"roots\":{\"claude\":{\"autoMergeTrusted\":true}}}");
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1));

        await rig.WaitForEnd("claude/Alpha-1");
        JsonElement env = Assert.Single(rig.Calls()).GetProperty("env");
        Assert.Equal("1", env.GetProperty(ClaudeReviewRunner.AutoMergeVariable).GetString());
        AssertOnlyTheFixedEnvironment(env);
    }

    /// <summary>Job 600: with <c>autoMergeTrusted</c> on, a trusted <c>factory</c> PR into <c>develop</c> gets
    /// <c>FACTORY_PR_AUTOMERGE</c> as an <c>Alpha</c> PR into <c>develop</c> does, and a <c>factory</c> release into
    /// <c>main</c> does not.</summary>
    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("factory", false, true)]
    [InlineData("Alpha", false, true)]
    [InlineData("factory", true, false)]
    public async Task Start_WithAutoMergeOn_PassesAutoMerge_ToAFactoryPrIntoDevelop_ButNotToARelease(string project,
        bool release, bool expected)
    {
        using Rig rig = new();
        rig.Watch.Change("{\"roots\":{\"claude\":{\"autoMergeTrusted\":true}}}");
        rig.Watch.Status.Update(status => status with
        {
            Prs =
            [
                new PrStatus
                {
                    Project = project, Number = 1, Title = "t", Author = "a", HeadSha = Alpha1.HeadSha,
                    HeadSeenAt = rig.Watch.Clock.GetUtcNow(), Trusted = true, Release = release,
                },
            ],
        });
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1 with { Project = project, Release = release }));

        await rig.WaitForEnd("claude/" + project + "-1");
        JsonElement call = Assert.Single(rig.Calls());
        string[] argv = [.. call.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!)];
        Assert.Contains("/factory pr --headless --project " + project + " 1", argv);
        JsonElement env = call.GetProperty("env");
        if (expected)
        {
            Assert.Equal("1", env.GetProperty(ClaudeReviewRunner.AutoMergeVariable).GetString());
        }
        else
        {
            Assert.False(env.TryGetProperty(ClaudeReviewRunner.AutoMergeVariable, out _));
        }

        AssertOnlyTheFixedEnvironment(env);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_WithTheSettingOff_PassesNoAutoMerge_ThoughPrWatchsOwnEnvironmentHoldsIt()
    {
        using Rig rig = new(readVariable: name => name == "FACTORY_PR_AUTOMERGE" ? "1" : null);
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1));

        await rig.WaitForEnd("claude/Alpha-1");
        JsonElement env = Assert.Single(rig.Calls()).GetProperty("env");
        Assert.False(env.TryGetProperty("FACTORY_PR_AUTOMERGE", out _));
        AssertOnlyTheFixedEnvironment(env);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_TakesAutoMergeFromTheSettingAtTheStart_NotFromALaterChange()
    {
        using Rig rig = new();
        rig.Watch.Change("{\"roots\":{\"claude\":{\"autoMergeTrusted\":true}}}");
        FakeClaude.SetStream(rig.Claude, "#wait", Result());

        Assert.True(rig.Runner.TryStart(Alpha1));
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Calls().Count == 1), "the first run to start");
        rig.Watch.Change("{\"roots\":{\"claude\":{\"autoMergeTrusted\":false}}}");
        FakeClaude.Release(rig.Claude);
        await rig.WaitForEnd("claude/Alpha-1");

        FakeClaude.SetStream(rig.Claude, Result());
        Assert.True(rig.Runner.TryStart(Alpha1 with { Number = 2 }));
        await rig.WaitForEnd("claude/Alpha-2");

        IReadOnlyList<JsonElement> calls = rig.Calls();
        Assert.Equal(2, calls.Count);
        Assert.Equal("1", calls[0].GetProperty("env").GetProperty("FACTORY_PR_AUTOMERGE").GetString());
        Assert.False(calls[1].GetProperty("env").TryGetProperty("FACTORY_PR_AUTOMERGE", out _));
    }

    // --- job 573, AC-7: the claude root's run and the ci rule of FACTORY_PR_AUTOMERGE ------------------

    /// <summary>With both roots set, a claude run starts in the claude root with its <c>FACTORY_PRS_DIR</c>;
    /// <c>FACTORY_PR_AUTOMERGE</c> needs the setting, no release and a <c>ci</c> that passes the claude rule (missing
    /// or <c>true</c>). <paramref name="ci"/> is the polled field ("missing" leaves it out).</summary>
    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("true", true, false, true)]
    [InlineData("missing", true, false, true)]
    [InlineData("false", true, false, false)]
    [InlineData("null", true, false, false)]
    [InlineData("\"true\"", true, false, false)]
    [InlineData("true", false, false, false)]
    [InlineData("missing", false, false, false)]
    [InlineData("true", true, true, false)]
    public async Task Start_OfAClaudePr_RunsInTheClaudeRoot_AndPassesAutoMergeOnlyWhenTheCiRulePasses(string ci,
        bool autoMerge, bool release, bool expected)
    {
        using Rig rig = new();
        rig.Watch.AddGame();
        rig.Watch.Change("{\"roots\":{\"claude\":{\"autoMergeTrusted\":" + (autoMerge ? "true" : "false") + "}}}");
        JsonObject polled = WatcherRig.Pr("Alpha", 1);
        if (ci != "missing")
        {
            polled["ci"] = JsonNode.Parse(ci);
        }

        if (release)
        {
            polled["release"] = true;
        }

        using JsonDocument document = JsonDocument.Parse(polled.ToJsonString());
        bool? read = PrRules.ReadCi(document.RootElement);
        Assert.Equal(ci == "missing" ? null : ci == "true", read);
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1 with { Ci = read, Release = release }));

        await rig.WaitForEnd("claude/Alpha-1");
        JsonElement call = Assert.Single(rig.Calls());
        Assert.Equal(Path.GetFullPath(Real(rig.Watch.Root)), Real(call.GetProperty("cwd").GetString()!));
        JsonElement env = call.GetProperty("env");
        Assert.Equal(Path.Combine(rig.Watch.Folder, "root-factory-prs"), env.GetProperty("FACTORY_PRS_DIR").GetString());
        if (expected)
        {
            Assert.Equal("1", env.GetProperty(ClaudeReviewRunner.AutoMergeVariable).GetString());
        }
        else
        {
            Assert.False(env.TryGetProperty(ClaudeReviewRunner.AutoMergeVariable, out _));
        }

        AssertOnlyTheFixedEnvironment(env);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_WithAStoredPrWhoseCiFails_PassesNoAutoMerge_ThoughThePickSaysTrue()
    {
        using Rig rig = new();
        rig.Watch.Change("{\"roots\":{\"claude\":{\"autoMergeTrusted\":true}}}");
        rig.Watch.Status.Update(status => status with
        {
            Prs =
            [
                new PrStatus
                {
                    Project = "Alpha", Number = 1, Title = "t", Author = "a", HeadSha = Alpha1.HeadSha,
                    HeadSeenAt = rig.Watch.Clock.GetUtcNow(), Trusted = true, Ci = false,
                },
            ],
        });
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1 with { Ci = true }));

        await rig.WaitForEnd("claude/Alpha-1");
        JsonElement env = Assert.Single(rig.Calls()).GetProperty("env");
        Assert.False(env.TryGetProperty(ClaudeReviewRunner.AutoMergeVariable, out _));
    }

    // --- job 574, AC-5 and AC-6: a game PR's run --------------------------------------------------

    private static readonly ReviewPick Kessa2 = new(RootKinds.Game, "Kessa", 2, Sha, true, null);

    /// <summary>AC-5: a trusted game pick runs <see cref="GameArgs.Argv"/> in the game root with its own
    /// <c>FACTORY_PRS_DIR</c>, under the key <c>game/Kessa-2</c>, with a ledger entry.</summary>
    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_OfAGamePr_RunsTheGameArgv_InTheGameRoot_UnderItsOwnKey()
    {
        using Rig rig = new();
        rig.Watch.AddGame();
        rig.Watch.Change("{\"maxBudgetUsd\":0.5}");
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Kessa2));

        await rig.WaitForEnd("game/Kessa-2");
        JsonElement call = Assert.Single(rig.Calls());
        string prs = Path.Combine(rig.Watch.Folder, "game-root-factory-prs");
        string[] argv = [.. call.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!)];
        Assert.Equal(GameArgs.Argv(rig.Claude, "Kessa", 2, "sonnet", 0.5, prs, mayMerge: false), argv);
        Assert.Equal("/game pr --headless --project Kessa 2", argv[2]);
        Assert.Equal(GameArgs.MergeRule, argv[^1]);
        Assert.DoesNotContain(argv, item => item.Contains("/factory pr", StringComparison.Ordinal));
        Assert.Equal(Path.GetFullPath(Real(rig.Watch.GameRoot)), Real(call.GetProperty("cwd").GetString()!));
        JsonElement env = call.GetProperty("env");
        Assert.Equal(prs, env.GetProperty("FACTORY_PRS_DIR").GetString());
        Assert.False(env.TryGetProperty(ClaudeReviewRunner.AutoMergeVariable, out _));
        AssertOnlyTheFixedEnvironment(env);
        Status status = rig.Watch.Status.Current;
        Assert.Equal(["game/Kessa-2"], status.Runs.Keys);
        Assert.Equal(RootKinds.Game, status.Runs["game/Kessa-2"].Root);
        Assert.Single(rig.Watch.Ledger.Entries);
    }

    /// <summary>AC-6: the game run's <c>Bash(*job.py pr merge*)</c> deny rule is left out only when the run may
    /// merge: auto-merge on with a JSON <c>true</c> ci and no release, or a <c>merge</c> request.
    /// <c>FACTORY_PR_AUTOMERGE</c> follows today's rule in every case. <paramref name="ci"/> is the polled field
    /// ("missing" leaves it out).</summary>
    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(false, "true", false, null, "none", true, false)]
    [InlineData(true, "missing", false, null, "none", true, false)]
    [InlineData(true, "null", false, null, "none", true, false)]
    [InlineData(true, "false", false, null, "none", true, false)]
    [InlineData(true, "true", true, null, "none", true, false)]
    [InlineData(true, "true", false, null, "none", false, true)]
    [InlineData(true, "true", false, "review", "same", false, true)]
    [InlineData(false, "missing", false, "merge", "same", false, false)]
    [InlineData(false, "true", true, "merge", "same", false, false)]
    [InlineData(false, "true", false, "review", "same", true, false)]
    [InlineData(false, "true", false, "cancel", "same", true, false)]
    // Round 2: a merge request whose tap named another head (stale) or that has no tap keeps the deny rule.
    [InlineData(false, "true", false, "merge", "other", true, false)]
    [InlineData(false, "missing", true, "merge", "other", true, false)]
    [InlineData(false, "true", false, "merge", "none", true, false)]
    [InlineData(true, "true", false, "merge", "other", false, true)]
    public async Task Start_OfAGamePr_DeniesPrMerge_UnlessTheRunMayMerge(bool autoMerge, string ci, bool release,
        string? request, string tapHead, bool denied, bool autoMergeVariable)
    {
        using Rig rig = new();
        rig.Watch.AddGame();
        rig.Watch.Change("{\"roots\":{\"game\":{\"autoMergeTrusted\":" + (autoMerge ? "true" : "false") + "}}}");
        JsonObject polled = WatcherRig.Pr("Kessa", 2);
        if (ci != "missing")
        {
            polled["ci"] = JsonNode.Parse(ci);
        }

        using JsonDocument document = JsonDocument.Parse(polled.ToJsonString());
        bool? read = PrRules.ReadCi(document.RootElement);
        if (tapHead != "none")
        {
            rig.Watch.Status.Update(status => status with
            {
                Taps = status.Taps.SetItem("game/Kessa-2", new TapStatus
                {
                    Root = RootKinds.Game,
                    Action = request ?? "review",
                    HeadSha = tapHead == "same" ? Sha : WatcherRig.ShaB,
                    At = rig.Watch.Clock.GetUtcNow(),
                }),
            });
        }

        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Kessa2 with { Ci = read, Release = release, Request = request }));

        await rig.WaitForEnd("game/Kessa-2");
        JsonElement call = Assert.Single(rig.Calls());
        string[] argv = [.. call.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!)];
        string prs = Path.Combine(rig.Watch.Folder, "game-root-factory-prs");
        Assert.Equal(GameArgs.Argv(rig.Claude, "Kessa", 2, "sonnet", BudgetOf(argv), prs, mayMerge: !denied), argv);
        Assert.Equal(denied, argv.Contains(GameArgs.MergeRule, StringComparer.Ordinal));
        Assert.Equal("--disallowedTools", argv[^(denied ? 5 : 4)]);
        JsonElement env = call.GetProperty("env");
        if (autoMergeVariable)
        {
            Assert.Equal("1", env.GetProperty(ClaudeReviewRunner.AutoMergeVariable).GetString());
        }
        else
        {
            Assert.False(env.TryGetProperty(ClaudeReviewRunner.AutoMergeVariable, out _));
        }

        // The deny rule is present whenever FACTORY_PR_AUTOMERGE is left out and no merge request with a Merge tap
        // for the pick's head was handed over.
        if (!autoMergeVariable && !(request == RequestWriter.Merge && tapHead == "same"))
        {
            Assert.True(denied);
        }

        AssertOnlyTheFixedEnvironment(env);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_OfAGamePr_WithAStoredPrWhoseCiIsMissing_DeniesPrMerge_ThoughThePickSaysTrue()
    {
        using Rig rig = new();
        rig.Watch.AddGame();
        rig.Watch.Change("{\"roots\":{\"game\":{\"autoMergeTrusted\":true}}}");
        rig.Watch.Status.Update(status => status with
        {
            Prs =
            [
                new PrStatus
                {
                    Root = RootKinds.Game, Project = "Kessa", Number = 2, Title = "t", Author = "a", HeadSha = Sha,
                    HeadSeenAt = rig.Watch.Clock.GetUtcNow(), Trusted = true, Ci = null,
                },
            ],
        });
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Kessa2 with { Ci = true }));

        await rig.WaitForEnd("game/Kessa-2");
        JsonElement call = Assert.Single(rig.Calls());
        Assert.Contains(GameArgs.MergeRule,
            call.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!));
        Assert.False(call.GetProperty("env").TryGetProperty(ClaudeReviewRunner.AutoMergeVariable, out _));
    }

    /// <summary>AC-4: with both roots set, a claude pick still runs <see cref="ClaudeArgs.Argv"/>, never the game
    /// lists.</summary>
    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_OfAClaudePr_WithBothRoots_StillRunsTheClaudeArgv()
    {
        using Rig rig = new();
        rig.Watch.AddGame();
        rig.Watch.Change("{\"maxBudgetUsd\":0.5}");
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1));

        await rig.WaitForEnd("claude/Alpha-1");
        string[] argv = [.. Assert.Single(rig.Calls()).GetProperty("argv").EnumerateArray()
            .Select(item => item.GetString()!)];
        Assert.Equal(ClaudeArgs.Argv(rig.Claude, "Alpha", 1, "sonnet", 0.5,
            Path.Combine(rig.Watch.Folder, "root-factory-prs")), argv);
        Assert.DoesNotContain(GameArgs.MergeRule, argv);
        Assert.DoesNotContain(GameArgs.Headless, argv);
    }

    // --- job 560: a release PR's run never gets FACTORY_PR_AUTOMERGE ------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public async Task Start_WithAutoMergeOn_PassesNoAutoMerge_ForAReleasePickOrAStoredReleasePr(bool pickRelease,
        bool storedRelease, bool expected)
    {
        using Rig rig = new();
        rig.Watch.Change("{\"roots\":{\"claude\":{\"autoMergeTrusted\":true}}}");
        rig.Watch.Status.Update(status => status with
        {
            Prs =
            [
                new PrStatus
                {
                    Project = "Alpha", Number = 1, Title = "t", Author = "a", HeadSha = Alpha1.HeadSha,
                    HeadSeenAt = rig.Watch.Clock.GetUtcNow(), Trusted = true, Release = storedRelease,
                },
            ],
        });
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1 with { Release = pickRelease }));

        await rig.WaitForEnd("claude/Alpha-1");
        JsonElement env = Assert.Single(rig.Calls()).GetProperty("env");
        if (expected)
        {
            Assert.Equal("1", env.GetProperty(ClaudeReviewRunner.AutoMergeVariable).GetString());
        }
        else
        {
            Assert.False(env.TryGetProperty(ClaudeReviewRunner.AutoMergeVariable, out _));
        }

        AssertOnlyTheFixedEnvironment(env);
    }

    /// <summary>AC-5: a new instance on a data folder whose status holds a release PR shows it as a release with
    /// Merge before any poll, and its first run (here a pick that does not say release, while the poll is held)
    /// gets no <c>FACTORY_PR_AUTOMERGE</c> though <c>autoMergeTrusted</c> is on.</summary>
    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Restart_WithAStoredReleasePr_ShowsMergeAndItsFirstRunGetsNoAutoMerge()
    {
        using PrWatchFactory factory = new();
        string root = TestFactoryRoot.Create(factory.TempFolder);
        FakeJobPy.Write(root, Path.Combine(factory.TempFolder, "poll-calls.jsonl"));
        FakeJobPy.SetOutput(root, "{\"prs\":[],\"skipped\":[]}");
        FakeJobPy.Hold(root);
        try
        {
            string calls = Path.Combine(factory.TempFolder, "claude-calls.jsonl");
            string claude = FakeClaude.Write(Path.Combine(factory.TempFolder, "claude-bin"), calls);
            FakeClaude.SetStream(claude, Result());
            FakeGit.UseGh(factory, Path.Combine(factory.TempFolder, "gh-bin"));
            factory.FactoryRoot = root;
            string data = factory.CreateDataFolder();
            RoundStatus round = new() { K = 1, HeadSha = Sha, Current = true, Clean = true, Commented = true, Tests = "pass" };
            Status stored = Status.Initial with
            {
                Prs =
                [
                    new PrStatus
                    {
                        Project = "Alpha", Number = 1, Title = "release v1.2.0", Author = "dev", HeadSha = Sha,
                        HeadSeenAt = FakeClock.DefaultNow.AddHours(-1), Trusted = true, Round = round, Release = true,
                    },
                ],
            };
            File.WriteAllBytes(Path.Combine(data, StatusStore.FileName),
                JsonSerializer.SerializeToUtf8Bytes(stored, PrWatchJson.FileOptions));
            JsonObject settings = new()
            {
                ["enabled"] = false,
                ["factoryRoot"] = root,
                ["claudePath"] = claude,
                ["autoMergeTrusted"] = true,
            };
            File.WriteAllText(Path.Combine(data, SettingsStore.FileName), settings.ToJsonString());
            using HttpClient client = factory.CreateTokenClient();

            using (JsonDocument view = JsonDocument.Parse(await client.GetStringAsync("/api/prs").WaitAsync(WatcherRig.Bound)))
            {
                JsonElement pr = Assert.Single(view.RootElement.GetProperty("prs").EnumerateArray());
                Assert.True(pr.GetProperty("release").GetBoolean());
                Assert.Equal("[\"merge\"]", pr.GetProperty("actions").GetRawText());
            }

            using (HttpResponseMessage posted = await client.PostAsync("/api/settings",
                new StringContent("{\"enabled\":true}", Encoding.UTF8, "application/json")).WaitAsync(WatcherRig.Bound))
            {
                Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
            }

            await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Started(root)), "the held poll");
            StatusStore status = factory.Services.GetRequiredService<StatusStore>();
            Assert.Empty(status.Current.RootPolls);
            Assert.True(factory.Services.GetRequiredService<IReviewRunner>().TryStart(Alpha1));
            await WatcherRig.WaitFor(() => Task.FromResult(
                status.Current.Runs.TryGetValue("claude/Alpha-1", out RunStatus? run) && run.EndedAt is not null), "the run's end");

            JsonElement env = Assert.Single(FakeJobPy.Calls(calls)).GetProperty("env");
            Assert.False(env.TryGetProperty(ClaudeReviewRunner.AutoMergeVariable, out _));
            Assert.Null(status.Current.LastPoll);
        }
        finally
        {
            // Released before the factory is disposed, on every path, so the held poll never outlives the test.
            FakeJobPy.Release(root);
        }
    }

    // --- job 552: the job's Read rule follows the pick's polled job -------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(null)]
    [InlineData("123-demo-job")]
    [InlineData("552-pr-job-labels.331ca0a7492d496a9c7ae9616c6a52e9")]
    public async Task Start_AddsTheJobReadRule_AsTheLastAllowedTool_OnlyForAPickWithAJob(string? job)
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1 with { Job = job }));

        await rig.WaitForEnd("claude/Alpha-1");
        string[] argv = [.. Assert.Single(rig.Calls()).GetProperty("argv").EnumerateArray()
            .Select(item => item.GetString()!)];
        // --allowedTools takes the rules as separate arguments, up to --disallowedTools.
        int from = Array.IndexOf(argv, "--allowedTools");
        int to = Array.IndexOf(argv, "--disallowedTools");
        string[] allowed = argv[(from + 1)..to];
        string[] expected =
        [
            "Bash(python3 factory/tools/job.py pr *)",
            "Read(factory/prs/**)",
            "Write(factory/prs/Alpha-1/round-*/*)",
            "Edit(factory/prs/Alpha-1/round-*/*)",
            "Agent",
        ];
        Assert.Equal(job is null ? expected : [.. expected, "Read(factory/jobs/" + job + "/**)"], allowed);
        Assert.Equal(ClaudeArgs.DisallowedTools, argv[(to + 1)..]);
        Assert.Single(argv, item => item == "--allowedTools");
        Assert.DoesNotContain(argv, item => item.StartsWith("Read(factory/jobs/", StringComparison.Ordinal)
            && job is null);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void Start_WithAJobThatIsNoJobId_StartsNothing()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.False(rig.Runner.TryStart(Alpha1 with { Job = "../x" }));

        Assert.Equal(StatusError.RunFailed, rig.Watch.Status.Current.LastError?.Code);
        Assert.Empty(rig.Calls());
    }

    // --- job 497: the git variables need a gh ---------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("missing")]
    [InlineData("not-executable")]
    [InlineData("quote")]
    public void Start_WithoutAUsableGh_StartsNothing_AndTakesNoLock(string how)
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-gh-" + Guid.NewGuid().ToString("N"));
        string bin = Path.Combine(folder, how == "quote" ? "it's" : "bin");
        try
        {
            Directory.CreateDirectory(bin);
            if (how != "missing")
            {
                string gh = FakeGit.WriteGh(bin);
                if (how == "not-executable")
                {
                    NotExecutable(gh);
                }
            }

            using Rig rig = new(ghFolder: bin);

            Assert.False(rig.Runner.TryStart(Alpha1));

            Assert.False(rig.Runner.IsBusy);
            Assert.Null(rig.Lock.Holder());
            Assert.Empty(rig.Watch.Status.Current.Runs);
            Assert.Empty(rig.Watch.Ledger.Entries);
            Assert.Empty(rig.Calls());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- AC-4: the claude path check -------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_FollowsARepointedLink_OnlyToATargetThatPassesTheCheck()
    {
        using Rig rig = new();
        string link = Path.Combine(rig.Watch.Folder, "link", "claude");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.CreateSymbolicLink(link, rig.Claude);
        rig.Watch.Change("{\"claudePath\":" + JsonSerializer.Serialize(link) + "}");
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");
        Assert.Equal(rig.Claude, Assert.Single(rig.Calls()).GetProperty("argv")[0].GetString());

        string plain = Path.Combine(rig.Watch.Folder, "plain");
        File.WriteAllText(plain, "#!/bin/sh\nexit 0\n");
        NotExecutable(plain);
        Repoint(link, plain);
        Assert.False(rig.Runner.TryStart(Alpha1 with { Number = 2 }));
        Assert.Equal(StatusError.ClaudeNotFound, rig.Watch.Status.Current.LastError?.Code);
        Assert.False(rig.Runner.IsBusy);
        Assert.Single(rig.Calls());
        Assert.False(rig.Watch.Status.Current.Runs.ContainsKey("claude/Alpha-2"));

        string other = FakeClaude.Write(Path.Combine(rig.Watch.Folder, "other"), rig.CallsFile);
        FakeClaude.SetStream(other, Result());
        Repoint(link, other);
        Assert.True(rig.Runner.TryStart(Alpha1 with { Number = 3 }));
        Assert.Null(rig.Watch.Status.Current.LastError);
        await rig.WaitForEnd("claude/Alpha-3");
        Assert.Equal(2, rig.Calls().Count);
        Assert.Equal(other, rig.Calls()[1].GetProperty("argv")[0].GetString());
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("missing")]
    [InlineData("not-executable")]
    [InlineData("directory")]
    [InlineData("dangling-link")]
    public void Start_WithAnUnusableClaude_StartsNothing_AndRecordsClaudeNotFound(string how)
    {
        using Rig rig = new();
        string path = rig.Claude;
        switch (how)
        {
            case "missing":
                File.Delete(path);
                break;
            case "not-executable":
                NotExecutable(path);
                break;
            case "directory":
                File.Delete(path);
                Directory.CreateDirectory(path);
                break;
            default:
                string link = Path.Combine(rig.Watch.Folder, "link");
                File.CreateSymbolicLink(link, path);
                rig.Watch.Change("{\"claudePath\":" + JsonSerializer.Serialize(link) + "}");
                File.Delete(path);
                break;
        }

        Assert.False(rig.Runner.TryStart(Alpha1));

        Assert.Equal(StatusError.ClaudeNotFound, rig.Watch.Status.Current.LastError?.Code);
        Assert.Empty(rig.Calls());
        Assert.False(rig.Runner.IsBusy);
        Assert.Empty(rig.Watch.Status.Current.Runs);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void Start_WithoutAModelForTheMode_StartsNothing_AndRecordsModelUnknown()
    {
        using Rig rig = new();
        File.WriteAllText(Path.Combine(rig.Watch.Root, "factory", "modes.json"),
            "{\"default\":\"quality\",\"modes\":{\"quality\":{\"models\":{\"builder\":\"opus\"}}}}");

        Assert.False(rig.Runner.TryStart(Alpha1));

        Assert.Equal(StatusError.ModelUnknown, rig.Watch.Status.Current.LastError?.Code);
        Assert.Empty(rig.Calls());
    }

    // --- AC-5: when a run starts -----------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_WritesTheStartBeforeReturning_AndStaysBusyUntilTheEndIsWritten()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, "#wait", Result());

        Assert.True(rig.Runner.TryStart(Alpha1));

        RunStatus started = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
        Assert.Equal(Sha, started.HeadSha);
        Assert.Equal(rig.Watch.Clock.GetUtcNow(), started.StartedAt);
        Assert.Null(started.EndedAt);
        Assert.True(rig.Runner.IsBusy);
        Assert.False(rig.Runner.TryStart(Alpha1 with { Number = 2 }));
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Calls().Count == 1), "the run to start");
        Assert.True(rig.Runner.IsBusy);

        FakeClaude.Release(rig.Claude);
        await WatcherRig.WaitFor(() => Task.FromResult(!rig.Runner.IsBusy), "IsBusy is false");
        Assert.NotNull(rig.Watch.Status.Current.Runs["claude/Alpha-1"].EndedAt);
        Assert.Single(rig.Calls());
        Assert.False(rig.Watch.Status.Current.Runs.ContainsKey("claude/Alpha-2"));
    }

    // --- job 449: the run records the request it was handed ---------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("merge")]
    [InlineData("review")]
    [InlineData("cancel")]
    [InlineData(null)]
    public async Task Start_RecordsThePicksRequest_InTheRunsEntry(string? request)
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1 with { Request = request }));

        Assert.Equal(request, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Request);
        await WatcherRig.WaitFor(
            () => Task.FromResult(rig.Watch.Status.Current.Runs["claude/Alpha-1"].EndedAt is not null), "the run's end");
        await WatcherRig.WaitFor(() => Task.FromResult(!rig.Runner.IsBusy), "IsBusy is false");
        RunStatus ended = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
        Assert.Equal(request, ended.Request);
        using JsonDocument file = JsonDocument.Parse(File.ReadAllBytes(rig.Watch.Status.Path));
        JsonElement stored = file.RootElement.GetProperty("runs").GetProperty("claude/Alpha-1").GetProperty("request");
        Assert.Equal(request, stored.ValueKind == JsonValueKind.Null ? null : stored.GetString());
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("disabled", 1)]
    [InlineData("Gamma", 1)]
    [InlineData("../Alpha", 1)]
    [InlineData("Alpha", 0)]
    [InlineData("Alpha", 1_000_000_000)]
    [InlineData("Alpha", -5)]
    public void Start_RefusesWhileDisabled_ForAnUnknownProject_OrANumberOutOfRange(string project, int number)
    {
        using Rig rig = new();
        if (project == "disabled")
        {
            rig.Watch.Change("{\"enabled\":false}");
            project = "Alpha";
        }

        Assert.False(rig.Runner.TryStart(new ReviewPick("claude", project, number, Sha, true, null)));

        Assert.Empty(rig.Calls());
        Assert.Empty(rig.Watch.Status.Current.Runs);
        Assert.Null(rig.Watch.Status.Current.LastError);
        Assert.False(rig.Runner.IsBusy);
    }

    // --- AC-6: reading the output ----------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Output_TakesTheLastResult_AnyError_AndSkipsLongAndNonJsonLines()
    {
        using Rig rig = new();
        string longResult = "{\"type\":\"result\",\"is_error\":false,\"total_cost_usd\":9.9,\"pad\":\""
            + new string('x', ClaudeReviewRunner.MaxLineBytes) + "\"}";
        FakeClaude.SetStream(rig.Claude,
            "not json at all MARKER-OUTPUT",
            "[1,2]",
            Result(cost: 0.1, isError: true, text: "MARKER-OUTPUT first"),
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"MARKER-OUTPUT\"}]}}",
            Result(cost: 0.3, usage: "{\"claude-sonnet-4-5\":{\"inputTokens\":10,\"outputTokens\":20,"
                + "\"costUSD\":0.3,\"note\":\"MARKER-OUTPUT\"},\"bad name!\":{\"inputTokens\":1}}"),
            longResult);
        FakeClaude.SetStderr(rig.Claude, "MARKER-STDERR something went wrong");

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        RunStatus run = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(0.3, run.CostUsd);
        Assert.True(run.IsError);
        Assert.Equal(RunStatus.Error, run.Result);
        IReadOnlyDictionary<string, double> sonnet = Assert.Single(run.ModelUsage!).Value;
        Assert.Equal("claude-sonnet-4-5", Assert.Single(run.ModelUsage!).Key);
        Assert.Equal(
            new Dictionary<string, double> { ["inputTokens"] = 10, ["outputTokens"] = 20, ["costUSD"] = 0.3 },
            sonnet);
        string file = File.ReadAllText(rig.Watch.Status.Path);
        Assert.DoesNotContain("MARKER", file, StringComparison.Ordinal);
        Assert.DoesNotContain("/factory pr", file, StringComparison.Ordinal);
        Assert.Equal(LoginStatus.Ok, rig.Watch.Status.Current.Login.State);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("ok", 0)]
    [InlineData("budget", 1)]
    [InlineData("error-exit", 1)]
    [InlineData("no-result", 0)]
    public async Task Output_GivesTheFixedResultCode(string kind, int exit)
    {
        using Rig rig = new();
        string expected;
        switch (kind)
        {
            case "ok":
                FakeClaude.SetStream(rig.Claude, Result(cost: 0.42));
                expected = RunStatus.Ok;
                break;
            case "budget":
                FakeClaude.SetStream(rig.Claude, Result(isError: true, subtype: ClaudeReviewRunner.BudgetSubtype));
                expected = RunStatus.Budget;
                break;
            case "error-exit":
                FakeClaude.SetStream(rig.Claude, Result());
                expected = RunStatus.Error;
                break;
            default:
                FakeClaude.SetStream(rig.Claude, "{\"type\":\"system\"}");
                expected = RunStatus.Error;
                break;
        }

        FakeClaude.SetExit(rig.Claude, exit);

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        RunStatus run = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
        Assert.Equal(expected, run.Result);
        Assert.Equal(exit, run.ExitCode);
        Assert.Equal(rig.Watch.Clock.GetUtcNow(), run.EndedAt);
        if (kind == "ok")
        {
            Assert.Equal(0.42, run.CostUsd);
            Assert.False(run.IsError);
        }

        if (kind == "no-result")
        {
            Assert.Null(run.IsError);
            Assert.Equal(LoginStatus.Unknown, rig.Watch.Status.Current.Login.State);
        }
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Output_Past32MiB_KillsTheRunWithItsTree_AsOutputTooLarge()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, "#flood");

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(RunStatus.OutputTooLarge, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        int pid = Assert.Single(rig.Calls()).GetProperty("pid").GetInt32();
        await WatcherRig.WaitFor(() => Task.FromResult(!WatcherRig.IsRunning(pid)), "the flood to be killed");
    }

    // --- AC-7: plan usage ------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task RateLimitEvents_UpdatePlanUsageWhileTheRunGoes_AndEndAtTheLast()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude,
            RateLimit(0.16, 0.05, "allowed", "1764158400"),
            "#wait",
            RateLimit(0.5, 0.3, "rejected", "\"2026-11-26T15:00:00Z\""),
            Result());

        Assert.True(rig.Runner.TryStart(Alpha1));
        await WatcherRig.WaitFor(
            () => Task.FromResult(rig.Watch.Status.Current.PlanUsage?.FiveHour?.Utilization == 0.16),
            "planUsage.fiveHour.utilization is 0.16");
        PlanUsage first = rig.Watch.Status.Current.PlanUsage!;
        Assert.True(rig.Runner.IsBusy);
        Assert.False(first.Limited);
        Assert.Equal(0.05, first.SevenDay?.Utilization);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1764158400), first.FiveHour?.ResetsAt);
        Assert.Equal(rig.Watch.Clock.GetUtcNow(), first.At);

        FakeClaude.Release(rig.Claude);
        await rig.WaitForEnd("claude/Alpha-1");

        PlanUsage last = rig.Watch.Status.Current.PlanUsage!;
        Assert.Equal(0.5, last.FiveHour?.Utilization);
        Assert.Equal(0.3, last.SevenDay?.Utilization);
        Assert.True(last.Limited);
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 15, 0, 0, TimeSpan.Zero), last.FiveHour?.ResetsAt);
    }

    // --- AC-8: timeout and stop ------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Timeout_OnTheRunnersClock_KillsTheRunWithItsTree()
    {
        using Rig rig = new(TimeSpan.FromSeconds(60));
        FakeClaude.SetStream(rig.Claude, RateLimit(0.16, 0.05, "allowed", "1764158400"), "#wait", Result());

        Assert.True(rig.Runner.TryStart(Alpha1));
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Watch.Status.Current.PlanUsage is not null),
            "the first event to be recorded");
        Assert.True(rig.Runner.IsBusy);
        rig.Watch.Clock.Advance(TimeSpan.FromSeconds(61));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(RunStatus.Timeout, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        int pid = Assert.Single(rig.Calls()).GetProperty("pid").GetInt32();
        await WatcherRig.WaitFor(() => Task.FromResult(!WatcherRig.IsRunning(pid)), "the run to be killed");
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Stop_KillsTheRunningRun_RecordsStopped_AndStartsNothingAfter()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, "#wait", Result());
        Assert.True(rig.Runner.TryStart(Alpha1));
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Calls().Count == 1), "the run to start");

        await rig.Runner.StopAsync(CancellationToken.None);

        Assert.False(rig.Runner.IsBusy);
        Assert.Equal(RunStatus.Stopped, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        int pid = rig.Calls()[0].GetProperty("pid").GetInt32();
        await WatcherRig.WaitFor(() => Task.FromResult(!WatcherRig.IsRunning(pid)), "the run to be killed");
        Assert.False(rig.Runner.TryStart(Alpha1 with { Number = 2 }));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task StoppingTheApp_KillsTheRun_AndRecordsStopped()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-run-stop-" + Guid.NewGuid().ToString("N"));
        try
        {
            string calls = Path.Combine(folder, "claude-calls.jsonl");
            string dataFolder;
            using (PrWatchFactory factory = new(folder, ownsFolder: false))
            {
                string root = TestFactoryRoot.Create(folder);
                FakeJobPy.Write(root, Path.Combine(folder, "poll-calls.jsonl"));
                FakeJobPy.SetOutput(root, "{\"prs\":[" + WatcherRig.Pr("Alpha", 1).ToJsonString() + "],\"skipped\":[]}");
                string claude = FakeClaude.Write(Path.Combine(folder, "claude-bin"), calls);
                FakeClaude.SetStream(claude, "#wait", Result());
                factory.FactoryRoot = root;
                JsonObject settings = new()
                {
                    ["enabled"] = true,
                    ["factoryRoot"] = root,
                    ["claudePath"] = claude,
                    ["quietMinutes"] = 0,
                };
                dataFolder = factory.CreateDataFolder();
                File.WriteAllText(Path.Combine(dataFolder, SettingsStore.FileName), settings.ToJsonString());
                FakeGit.UseGh(factory, Path.Combine(folder, "gh-bin"));
                using HttpClient client = factory.CreateTokenClient();
                await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Calls(calls).Count >= 1), "the run to start");
                Assert.True(factory.Services.GetRequiredService<IReviewRunner>().IsBusy);
            }

            int pid = FakeJobPy.Calls(calls)[0].GetProperty("pid").GetInt32();
            await WatcherRig.WaitFor(() => Task.FromResult(!WatcherRig.IsRunning(pid)), "the run to be killed");
            using JsonDocument status = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dataFolder, StatusStore.FileName)));
            Assert.Equal("stopped", status.RootElement.GetProperty("runs").GetProperty("claude/Alpha-1").GetProperty("result").GetString());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- AC-9: the login -------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("result")]
    [InlineData("stderr")]
    public async Task AuthError_SetsNeedsLogin_AndTheWatcherStartsNothingThen(string where)
    {
        using Rig rig = new();
        if (where == "result")
        {
            FakeClaude.SetStream(rig.Claude, Result(isError: true, text: "Invalid API key · Please run /login"));
        }
        else
        {
            FakeClaude.SetStream(rig.Claude, "{\"type\":\"system\"}");
            FakeClaude.SetStderr(rig.Claude, "Error: Not logged in. Run claude auth login.");
            FakeClaude.SetExit(rig.Claude, 1);
        }

        using Watcher watcher = new(rig.Watch.Settings, rig.Watch.Status,
            new PollRunner(TimeSpan.FromSeconds(60)), rig.Watch.Check, rig.Watch.Tag, rig.Runner,
            rig.Watch.Ledger, rig.Watch.Clock);
        rig.Watch.Output([WatcherRig.Pr("Alpha", 1)]);
        await watcher.PollOnceAsync(CancellationToken.None);
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(RunStatus.Auth, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        Assert.Equal(LoginStatus.NeedsLogin, rig.Watch.Status.Current.Login.State);

        rig.Watch.Output([WatcherRig.Pr("Alpha", 1), WatcherRig.Pr("Alpha", 2)]);
        await watcher.PollOnceAsync(CancellationToken.None);
        rig.Watch.Clock.Advance(TimeSpan.FromHours(2));
        await watcher.PollOnceAsync(CancellationToken.None);

        Assert.Single(rig.Calls());
        Assert.Null(rig.Watch.Status.Current.Pick);
        Assert.False(rig.Runner.IsBusy);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Stderr_WithoutAnAuthText_OrWithAResult_IsNoAuthError()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());
        FakeClaude.SetStderr(rig.Claude, "warning: please /login soon");

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(RunStatus.Ok, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        Assert.Equal(LoginStatus.Ok, rig.Watch.Status.Current.Login.State);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Timeout_AfterAnAuthResult_KeepsTheLoginState_AndTheWatcherStartsTheNextRun()
    {
        using Rig rig = new(TimeSpan.FromSeconds(60));
        FakeClaude.SetStream(rig.Claude, Result(isError: true, text: "Invalid API key · Please run /login"),
            RateLimit(0.16, 0.05, "allowed", "1764158400"), "#wait");
        string before = rig.Watch.Status.Current.Login.State;

        using Watcher watcher = new(rig.Watch.Settings, rig.Watch.Status,
            new PollRunner(TimeSpan.FromSeconds(60)), rig.Watch.Check, rig.Watch.Tag, rig.Runner,
            rig.Watch.Ledger, rig.Watch.Clock);
        rig.Watch.Output([WatcherRig.Pr("Alpha", 1)]);
        await watcher.PollOnceAsync(CancellationToken.None);
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Watch.Status.Current.PlanUsage is not null),
            "the result line and the rate-limit event to be read");
        Assert.True(rig.Runner.IsBusy);
        rig.Watch.Clock.Advance(TimeSpan.FromSeconds(61));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(RunStatus.Timeout, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        Assert.NotEqual(LoginStatus.NeedsLogin, rig.Watch.Status.Current.Login.State);
        Assert.Equal(before, rig.Watch.Status.Current.Login.State);

        FakeClaude.SetStream(rig.Claude, Result());
        rig.Watch.Output([WatcherRig.Pr("Alpha", 1), WatcherRig.Pr("Alpha", 2)]);
        await watcher.PollOnceAsync(CancellationToken.None);
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Calls().Count == 2), "the next run to start");
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Timeout_WithAnAuthTextOnStderr_KeepsTheLoginState()
    {
        using Rig rig = new(TimeSpan.FromSeconds(60));
        FakeClaude.SetStream(rig.Claude, "{\"type\":\"system\"}", "#wait");
        FakeClaude.SetStderr(rig.Claude, "Error: Not logged in. Run claude auth login.");
        string before = rig.Watch.Status.Current.Login.State;

        Assert.True(rig.Runner.TryStart(Alpha1));
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Calls().Count == 1), "the run to start");
        Assert.True(rig.Runner.IsBusy);
        rig.Watch.Clock.Advance(TimeSpan.FromSeconds(61));
        await rig.WaitForEnd("claude/Alpha-1");

        RunStatus run = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
        Assert.Equal(RunStatus.Timeout, run.Result);
        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal(before, rig.Watch.Status.Current.Login.State);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Stop_AfterAnAuthResult_IsNoNeedsLogin()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result(isError: true, text: "Invalid API key · Please run /login"),
            RateLimit(0.16, 0.05, "allowed", "1764158400"), "#wait");
        string before = rig.Watch.Status.Current.Login.State;

        Assert.True(rig.Runner.TryStart(Alpha1));
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Watch.Status.Current.PlanUsage is not null),
            "the result line and the rate-limit event to be read");
        await rig.Runner.StopAsync(CancellationToken.None);
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(RunStatus.Stopped, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        Assert.NotEqual(LoginStatus.NeedsLogin, rig.Watch.Status.Current.Login.State);
        Assert.Equal(before, rig.Watch.Status.Current.Login.State);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Timeout_AfterAGoodResult_SetsTheLoginOk()
    {
        using Rig rig = new(TimeSpan.FromSeconds(60));
        FakeClaude.SetStream(rig.Claude, Result(), RateLimit(0.16, 0.05, "allowed", "1764158400"), "#wait");
        Assert.NotEqual(LoginStatus.Ok, rig.Watch.Status.Current.Login.State);

        Assert.True(rig.Runner.TryStart(Alpha1));
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Watch.Status.Current.PlanUsage is not null),
            "the result line and the rate-limit event to be read");
        rig.Watch.Clock.Advance(TimeSpan.FromSeconds(61));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(RunStatus.Timeout, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        Assert.Equal(LoginStatus.Ok, rig.Watch.Status.Current.Login.State);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task IoError_AfterAnAuthResult_KeepsTheLoginState()
    {
        using Rig rig = new(afterOutputRead: () => throw new IOException("test"));
        FakeClaude.SetStream(rig.Claude, Result(isError: true, text: "Invalid API key · Please run /login"));
        string before = rig.Watch.Status.Current.Login.State;
        Assert.NotEqual(LoginStatus.Ok, before);

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(RunStatus.Error, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        Assert.Equal(before, rig.Watch.Status.Current.Login.State);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task IoError_AfterAGoodResult_SetsTheLoginOk()
    {
        using Rig rig = new(afterOutputRead: () => throw new IOException("test"));
        FakeClaude.SetStream(rig.Claude, Result());
        Assert.NotEqual(LoginStatus.Ok, rig.Watch.Status.Current.Login.State);

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(RunStatus.Error, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        Assert.Equal(LoginStatus.Ok, rig.Watch.Status.Current.Login.State);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task PostSettings_ResetsNeedsLoginToUnknown()
    {
        using PrWatchFactory factory = new();
        factory.TestServices = services => services.AddSingleton<IReviewRunner>(new FakeReviewRunner());
        using HttpClient client = factory.CreateTokenClient();
        StatusStore store = factory.Services.GetRequiredService<StatusStore>();
        store.Update(status => status with { Login = new LoginStatus { State = LoginStatus.NeedsLogin } });

        using (HttpResponseMessage bad = await client.PostAsync("/api/settings",
            new StringContent("{\"pollMinutes\":0}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }

        Assert.Equal(LoginStatus.NeedsLogin, store.Current.Login.State);
        using HttpResponseMessage posted = await client.PostAsync("/api/settings",
            new StringContent("{\"pollMinutes\":5}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        using JsonDocument status = JsonDocument.Parse(await client.GetStringAsync("/api/status"));
        Assert.Equal("unknown", status.RootElement.GetProperty("login").GetProperty("state").GetString());
    }

    // --- AC-10: the credential's expiry ----------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("iso")]
    [InlineData("seconds")]
    [InlineData("milliseconds")]
    public async Task CredentialExpiresAt_IsStored_AndExpiresSoonFollowsTheClock(string form)
    {
        using Rig rig = new();
        DateTimeOffset expires = FakeClock.DefaultNow.AddDays(8);
        string value = form switch
        {
            "iso" => "\"2026-12-04T10:00:00.000Z\"",
            "seconds" => expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            _ => expires.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        };
        FakeClaude.SetStream(rig.Claude, Result(extra: ",\"credential_expires_at\":" + value));

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(expires, rig.Watch.Status.Current.Login.CredentialExpiresAt);
        Assert.False(rig.Watch.Status.Current.Login.ExpiresSoon);

        rig.Watch.Clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromSeconds(1));
        await rig.Watch.Poll();
        Assert.False(rig.Watch.Status.Current.Login.ExpiresSoon);

        rig.Watch.Clock.Advance(TimeSpan.FromSeconds(2));
        await rig.Watch.Poll();
        Assert.True(rig.Watch.Status.Current.Login.ExpiresSoon);
        Assert.Equal(expires, rig.Watch.Status.Current.Login.CredentialExpiresAt);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task CredentialExpiresAt_WithinSevenDaysAtRunEnd_SetsExpiresSoon()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result(extra: ",\"credential_expires_at\":\"2026-11-30T10:00:00Z\""));

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.True(rig.Watch.Status.Current.Login.ExpiresSoon);
    }

    // --- token brake (item 5, AC-7, AC-8) -------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public void Start_WhileTheBrakeHolds_StartsNoClaude_AndWritesNoLedgerEntry()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());
        DateTimeOffset now = rig.Watch.Clock.GetUtcNow();
        rig.Watch.Ledger.Start(now.AddMinutes(-30));
        rig.Watch.Ledger.Start(now.AddMinutes(-20));
        rig.Watch.Ledger.Start(now.AddMinutes(-10));

        Assert.False(rig.Runner.TryStart(Alpha1));

        Assert.False(rig.Runner.IsBusy);
        Assert.Empty(rig.Calls());
        Assert.Equal(3, rig.Watch.Ledger.Entries.Count);
        Assert.False(rig.Watch.Status.Current.Runs.ContainsKey("claude/Alpha-1"));
        Assert.Equal(
            new BrakeStatus { Holding = true, Reason = TokenBrake.RunsPerHour, Until = now.AddMinutes(30) },
            rig.Watch.Status.Current.Brake);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task End_TakesTheLastResultsCostIntoTheLedger_AndARateLimitLeavesTheBrakeHolding()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude,
            Result(cost: 0.25),
            RateLimit(0.5, 0.3, "rejected", "\"2026-11-26T15:00:00Z\""),
            Result(cost: 0.6));

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        LedgerEntry entry = Assert.Single(rig.Watch.Ledger.Entries);
        Assert.Equal(rig.Watch.Clock.GetUtcNow(), entry.StartedAt);
        Assert.Equal(rig.Watch.Clock.GetUtcNow(), entry.EndedAt);
        Assert.Equal(0.6, entry.CostUsd);
        Assert.Equal(entry, Assert.Single(new UsageLedger(rig.Watch.DataFolder, rig.Watch.Status, rig.Watch.Clock).Entries));
        Assert.Equal(
            new BrakeStatus
            {
                Holding = true,
                Reason = TokenBrake.RateLimited,
                Until = new DateTimeOffset(2026, 11, 26, 15, 0, 0, TimeSpan.Zero),
            },
            rig.Watch.Status.Current.Brake);
        Assert.False(rig.Runner.TryStart(Alpha1 with { Number = 2 }));
        Assert.Single(rig.Calls());
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_AddsTheLedgerEntryWhileTheRunGoes_AndARunWithoutAResultKeepsNoCost()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, "{\"type\":\"system\"}", "#wait");
        DateTimeOffset startedAt = rig.Watch.Clock.GetUtcNow();

        Assert.True(rig.Runner.TryStart(Alpha1));

        LedgerEntry started = Assert.Single(rig.Watch.Ledger.Entries);
        Assert.Equal(new LedgerEntry { StartedAt = startedAt }, started);
        Assert.True(rig.Runner.IsBusy);
        rig.Watch.Clock.Advance(TimeSpan.FromMinutes(3));
        FakeClaude.Release(rig.Claude);
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(new LedgerEntry { StartedAt = startedAt, EndedAt = startedAt.AddMinutes(3), CostUsd = null },
            Assert.Single(rig.Watch.Ledger.Entries));
        Assert.Equal(new BrakeStatus(), rig.Watch.Status.Current.Brake);
    }

    // --- job 428: the update lock -----------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task FailedCheck_StartsNoClaude_AndTakesNoLock_AndTheNextPollRunsTheSameHead()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());
        rig.Watch.Output([WatcherRig.Pr("Alpha", 1, request: "review")]);
        rig.Watch.Check.Answer = _ => PrWaiting.Unreachable;
        using Watcher watcher = new(rig.Watch.Settings, rig.Watch.Status,
            new PollRunner(TimeSpan.FromSeconds(60)), rig.Watch.Check, rig.Watch.Tag, rig.Runner,
            rig.Watch.Ledger, rig.Watch.Clock);

        await watcher.PollOnceAsync(CancellationToken.None);

        Assert.Empty(rig.Calls());
        Assert.False(rig.Runner.IsBusy);
        Assert.False(Directory.Exists(rig.Lock.Path));
        Assert.Empty(rig.Watch.Ledger.Entries);
        Assert.Empty(rig.Watch.Status.Current.Runs);

        rig.Watch.Check.Answer = _ => null;
        await watcher.PollOnceAsync(CancellationToken.None);
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Single(rig.Calls());
        Assert.Equal("review", rig.Watch.Status.Current.Runs["claude/Alpha-1"].Request);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task UpdateLock_IsHeldWithTheMarkerWhileTheRunGoes_AndGoneWhenItEnds()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, "#wait", Result());

        Assert.True(rig.Runner.TryStart(Alpha1));

        Assert.True(Directory.Exists(rig.Lock.Path));
        Assert.True(File.Exists(rig.Lock.MarkerPath));
        Assert.Equal(LockHolder.Run, rig.Watch.Status.Current.UpdateLock);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(rig.Lock.Path));
        }

        FakeClaude.Release(rig.Claude);
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.False(Directory.Exists(rig.Lock.Path));
        Assert.Null(rig.Watch.Status.Current.UpdateLock);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task UpdateLock_HeldByTheUpdater_StartsNothing_LeavesItAlone_AndTheNextPickRunsOnceItIsGone()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());
        Directory.CreateDirectory(rig.Lock.Path);
        string inside = Path.Combine(rig.Lock.Path, "updater-file");
        File.WriteAllText(inside, "keep");
        DateTime old = new(2026, 11, 26, 8, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(rig.Lock.Path, old);

        Assert.False(rig.Runner.TryStart(Alpha1));

        Assert.Empty(rig.Calls());
        Assert.False(rig.Runner.IsBusy);
        Assert.Equal(LockHolder.Updater, rig.Watch.Status.Current.UpdateLock);
        Assert.False(rig.Watch.Status.Current.Runs.ContainsKey("claude/Alpha-1"));
        Assert.Empty(rig.Watch.Ledger.Entries);
        Assert.Equal(["updater-file"], Directory.GetFileSystemEntries(rig.Lock.Path).Select(Path.GetFileName));
        Assert.Equal("keep", File.ReadAllText(inside));
        Assert.Equal(old, Directory.GetLastWriteTimeUtc(rig.Lock.Path));

        Directory.Delete(rig.Lock.Path, recursive: true);
        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Single(rig.Calls());
        Assert.Null(rig.Watch.Status.Current.UpdateLock);
        Assert.False(Directory.Exists(rig.Lock.Path));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task UpdateLock_IsTouchedEveryTenMinutesOfTheRunnersClock()
    {
        // A run timeout past the 80 min the clock moves, so the run is still going at every check.
        using Rig rig = new(TimeSpan.FromHours(24));
        FakeClaude.SetStream(rig.Claude, "#wait", Result());
        Assert.True(rig.Runner.TryStart(Alpha1));
        DateTime old = new(2026, 11, 26, 8, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(rig.Lock.Path, old);

        rig.Watch.Clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(old, Directory.GetLastWriteTimeUtc(rig.Lock.Path));
        rig.Watch.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(rig.Watch.Clock.GetUtcNow().UtcDateTime, Directory.GetLastWriteTimeUtc(rig.Lock.Path));
        for (int round = 0; round < 7; round++)
        {
            rig.Watch.Clock.Advance(TimeSpan.FromMinutes(10));
            Assert.Equal(rig.Watch.Clock.GetUtcNow().UtcDateTime, Directory.GetLastWriteTimeUtc(rig.Lock.Path));
        }

        Assert.True(rig.Runner.IsBusy);
        FakeClaude.Release(rig.Claude);
        await rig.WaitForEnd("claude/Alpha-1");
        Assert.False(Directory.Exists(rig.Lock.Path));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("link-to-a-folder-with-the-marker")]
    [InlineData("dangling-link")]
    [InlineData("file")]
    public void UpdateLock_ThatIsASymlinkOrAFile_CountsAsTheUpdater_IsNeverFollowedOrDeleted_AndStartsNoRun(
        string how)
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());
        string target = Path.Combine(rig.Watch.Folder, "elsewhere");
        string targetMarker = Path.Combine(target, UpdateLock.MarkerName);
        switch (how)
        {
            case "link-to-a-folder-with-the-marker":
                Directory.CreateDirectory(target);
                File.WriteAllText(targetMarker, "");
                Directory.CreateSymbolicLink(rig.Lock.Path, target);
                break;
            case "dangling-link":
                Directory.CreateSymbolicLink(rig.Lock.Path, target);
                break;
            default:
                File.WriteAllText(rig.Lock.Path, "a file");
                break;
        }

        Assert.Equal(LockHolder.Updater, rig.Lock.Holder());
        Assert.False(rig.Lock.Release());
        Assert.False(rig.Runner.TryStart(Alpha1));

        Assert.Empty(rig.Calls());
        Assert.Equal(LockHolder.Updater, rig.Watch.Status.Current.UpdateLock);
        if (how == "file")
        {
            Assert.Equal("a file", File.ReadAllText(rig.Lock.Path));
        }
        else
        {
            Assert.Equal(target, new FileInfo(rig.Lock.Path).LinkTarget);
        }

        if (how == "link-to-a-folder-with-the-marker")
        {
            Assert.True(File.Exists(targetMarker));
            Assert.Equal([UpdateLock.MarkerName], Directory.GetFileSystemEntries(target).Select(Path.GetFileName));
        }
    }

    // --- job 442: a failure after the process started kills the run ----------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_ThatFailsAfterTheProcessStarted_KillsIt_ReleasesTheLock_AndRecordsRunFailed()
    {
        Rig? rigRef = null;
        using Rig rig = new(afterProcessStart: () =>
        {
            WaitForTheStart(rigRef!);
            throw new InvalidOperationException("hook");
        });
        rigRef = rig;
        FakeClaude.SetStream(rig.Claude, "#wait", Result());

        Assert.False(rig.Runner.TryStart(Alpha1));

        int pid = FakeClaude.StartedPid(rig.Claude)!.Value;
        await WatcherRig.WaitFor(() => Task.FromResult(!WatcherRig.IsRunning(pid)), "the failed start to be killed");
        Assert.False(rig.Runner.IsBusy);
        Assert.Null(rig.Lock.Holder());
        Assert.False(Directory.Exists(rig.Lock.Path));
        Assert.NotEqual(LockHolder.Run, rig.Watch.Status.Current.UpdateLock);
        Assert.Equal(StatusError.RunFailed, rig.Watch.Status.Current.LastError?.Code);
        Assert.False(rig.Watch.Status.Current.Runs.ContainsKey("claude/Alpha-1"));
        Assert.Empty(rig.Watch.Ledger.Entries);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Start_AfterAFailedStart_RunsTheSamePickToItsEnd()
    {
        Rig? rigRef = null;
        int starts = 0;
        using Rig rig = new(afterProcessStart: () =>
        {
            if (Interlocked.Increment(ref starts) == 1)
            {
                WaitForTheStart(rigRef!);
                throw new InvalidOperationException("hook");
            }
        });
        rigRef = rig;
        FakeClaude.SetStream(rig.Claude, "#wait", Result());

        Assert.False(rig.Runner.TryStart(Alpha1));
        int pid = FakeClaude.StartedPid(rig.Claude)!.Value;
        await WatcherRig.WaitFor(() => Task.FromResult(!WatcherRig.IsRunning(pid)), "the failed start to be killed");

        FakeClaude.SetStream(rig.Claude, Result());
        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        Assert.Equal(RunStatus.Ok, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
        Assert.NotEqual(pid, Assert.Single(rig.Calls()).GetProperty("pid").GetInt32());
        Assert.Null(rig.Lock.Holder());
        Assert.Null(rig.Watch.Status.Current.UpdateLock);
        Assert.Null(rig.Watch.Status.Current.LastError);
        Assert.NotNull(Assert.Single(rig.Watch.Ledger.Entries).EndedAt);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("always")]
    [InlineData("once")]
    public async Task Start_WhoseStatusWriteThrows_KillsTheRun_NeverThrows_AndEndsTheLedgerEntry(string how)
    {
        Rig? rigRef = null;
        int writes = 0;
        using Rig rig = new(afterProcessStart: () =>
        {
            Rig self = rigRef!;
            WaitForTheStart(self);
            self.Watch.Status.BeforeSave = next => how == "always" || Interlocked.Increment(ref writes) == 1
                ? throw new InvalidOperationException("status")
                : next;
        });
        rigRef = rig;
        FakeClaude.SetStream(rig.Claude, "#wait", Result());

        bool started = rig.Runner.TryStart(Alpha1);
        rig.Watch.Status.BeforeSave = next => next;

        Assert.False(started);
        int pid = FakeClaude.StartedPid(rig.Claude)!.Value;
        await WatcherRig.WaitFor(() => Task.FromResult(!WatcherRig.IsRunning(pid)), "the failed start to be killed");
        Assert.False(rig.Runner.IsBusy);
        Assert.Null(rig.Lock.Holder());
        Assert.False(Directory.Exists(rig.Lock.Path));
        Assert.False(rig.Watch.Status.Current.Runs.ContainsKey("claude/Alpha-1"));
        LedgerEntry entry = Assert.Single(rig.Watch.Ledger.Entries);
        Assert.NotNull(entry.EndedAt);
        Assert.Null(entry.CostUsd);
        if (how == "once")
        {
            Assert.Equal(StatusError.RunFailed, rig.Watch.Status.Current.LastError?.Code);
            Assert.Null(rig.Watch.Status.Current.UpdateLock);
        }
    }

    // --- job 444: every non-fatal write error is caught ---------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Run_WhoseLedgerWritesAlwaysThrow_EndsNormally_ReleasesTheLock_AndTheNextRunGoes()
    {
        using Rig rig = new();
        rig.Watch.Ledger.Writer = (_, _) => throw new InvalidOperationException("ledger-marker");
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1));

        await WatcherRig.WaitFor(() => Task.FromResult(!rig.Runner.IsBusy
            && rig.Watch.Status.Current.Runs.TryGetValue("claude/Alpha-1", out RunStatus? run)
            && run.Result == RunStatus.Ok), "runs[Alpha-1].result is ok");
        Assert.Null(rig.Lock.Holder());
        Assert.False(Directory.Exists(rig.Lock.Path));
        Assert.Equal(StatusError.LedgerWriteFailed, rig.Watch.Status.Current.LastError?.Code);
        LedgerEntry entry = Assert.Single(rig.Watch.Ledger.Entries);
        Assert.NotNull(entry.EndedAt);

        Assert.True(rig.Runner.TryStart(Alpha1 with { Number = 2 }));
        await rig.WaitForEnd("claude/Alpha-2");
        Assert.Equal(RunStatus.Ok, rig.Watch.Status.Current.Runs["claude/Alpha-2"].Result);
    }

    // --- job 443: a kill stops the output reads ----------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Timeout_WithAnOrphanHoldingThePipes_EndsTheRun_ReleasesTheLock_AndTheNextRunGoes()
    {
        using Rig rig = new(TimeSpan.FromSeconds(60));
        try
        {
            FakeClaude.SetStream(rig.Claude, "#orphan", "#wait", Result());
            string before = rig.Watch.Status.Current.Login.State;

            Assert.True(rig.Runner.TryStart(Alpha1));
            int orphan = await WaitForTheOrphan(rig);
            Assert.True(rig.Runner.IsBusy);
            rig.Watch.Clock.Advance(TimeSpan.FromSeconds(61));
            await rig.WaitForEnd("claude/Alpha-1");

            RunStatus run = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
            Assert.Equal(RunStatus.Timeout, run.Result);
            Assert.NotNull(run.EndedAt);
            Assert.False(rig.Runner.IsBusy);
            Assert.False(Directory.Exists(rig.Lock.Path));
            Assert.Null(rig.Watch.Status.Current.UpdateLock);
            Assert.Equal(before, rig.Watch.Status.Current.Login.State);
            Assert.True(WatcherRig.IsRunning(orphan), "the orphan is still alive");

            FakeClaude.SetStream(rig.Claude, Result());
            Assert.True(rig.Runner.TryStart(Alpha1 with { Number = 2 }));
            await rig.WaitForEnd("claude/Alpha-2");
            Assert.Equal(RunStatus.Ok, rig.Watch.Status.Current.Runs["claude/Alpha-2"].Result);
        }
        finally
        {
            EndTheOrphan(rig);
        }
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Stop_WithAnOrphanHoldingThePipes_Returns_AndRecordsStopped()
    {
        using Rig rig = new();
        try
        {
            FakeClaude.SetStream(rig.Claude, "#orphan", "#wait", Result());
            string before = rig.Watch.Status.Current.Login.State;

            Assert.True(rig.Runner.TryStart(Alpha1));
            int orphan = await WaitForTheOrphan(rig);
            // A guard, not a delay: the stop must come back long before this; a TimeoutException fails the test.
            await rig.Runner.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            RunStatus run = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
            Assert.Equal(RunStatus.Stopped, run.Result);
            Assert.NotNull(run.EndedAt);
            Assert.False(rig.Runner.IsBusy);
            Assert.False(Directory.Exists(rig.Lock.Path));
            Assert.Equal(before, rig.Watch.Status.Current.Login.State);
            Assert.True(WatcherRig.IsRunning(orphan), "the orphan is still alive");
        }
        finally
        {
            EndTheOrphan(rig);
        }
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Flood_WithAnOrphanHoldingThePipes_EndsAsOutputTooLarge()
    {
        using Rig rig = new();
        try
        {
            FakeClaude.SetStream(rig.Claude, "#orphan", "#flood");

            Assert.True(rig.Runner.TryStart(Alpha1));
            await rig.WaitForEnd("claude/Alpha-1");

            RunStatus run = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
            Assert.Equal(RunStatus.OutputTooLarge, run.Result);
            Assert.NotNull(run.EndedAt);
            Assert.False(Directory.Exists(rig.Lock.Path));
            int orphan = await WaitForTheOrphan(rig);
            Assert.True(WatcherRig.IsRunning(orphan), "the orphan is still alive");
        }
        finally
        {
            EndTheOrphan(rig);
        }
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Exit_WithAnOrphanHoldingThePipes_IsEndedByTheTimeout()
    {
        using Rig rig = new(TimeSpan.FromSeconds(60));
        try
        {
            FakeClaude.SetStream(rig.Claude, "#orphan", Result());
            FakeClaude.SetExit(rig.Claude, 0);

            Assert.True(rig.Runner.TryStart(Alpha1));
            int orphan = await WaitForTheOrphan(rig);
            int pid = FakeClaude.StartedPid(rig.Claude)!.Value;
            await WatcherRig.WaitFor(() => Task.FromResult(!WatcherRig.IsRunning(pid)), "the fake claude to exit");
            Assert.True(rig.Runner.IsBusy);
            rig.Watch.Clock.Advance(TimeSpan.FromSeconds(61));
            await rig.WaitForEnd("claude/Alpha-1");

            RunStatus run = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
            Assert.Equal(RunStatus.Timeout, run.Result);
            Assert.NotNull(run.EndedAt);
            Assert.False(Directory.Exists(rig.Lock.Path));
            Assert.True(WatcherRig.IsRunning(orphan), "the orphan is still alive");
        }
        finally
        {
            EndTheOrphan(rig);
        }
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Timeout_WithAnOrphanAndAnAuthTextOnStderr_IsNoNeedsLogin()
    {
        using Rig rig = new(TimeSpan.FromSeconds(60));
        try
        {
            FakeClaude.SetStream(rig.Claude, "#orphan", "#wait");
            FakeClaude.SetStderr(rig.Claude, "Error: Not logged in. Run claude auth login.");
            FakeClaude.SetExit(rig.Claude, 1);
            string before = rig.Watch.Status.Current.Login.State;

            Assert.True(rig.Runner.TryStart(Alpha1));
            await WaitForTheOrphan(rig);
            rig.Watch.Clock.Advance(TimeSpan.FromSeconds(61));
            await rig.WaitForEnd("claude/Alpha-1");

            Assert.Equal(RunStatus.Timeout, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
            Assert.NotEqual(LoginStatus.NeedsLogin, rig.Watch.Status.Current.Login.State);
            Assert.Equal(before, rig.Watch.Status.Current.Login.State);
        }
        finally
        {
            EndTheOrphan(rig);
        }
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task StopAndDispose_AfterTheRunEnded_DoNotThrow()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());

        Assert.True(rig.Runner.TryStart(Alpha1));
        await rig.WaitForEnd("claude/Alpha-1");

        Exception? stop = await Record.ExceptionAsync(() => rig.Runner.StopAsync(CancellationToken.None));
        Exception? dispose = Record.Exception(rig.Runner.Dispose);
        Assert.Null(stop);
        Assert.Null(dispose);
        Assert.Equal(RunStatus.Ok, rig.Watch.Status.Current.Runs["claude/Alpha-1"].Result);
    }

    /// <summary>Waits until the grandchild of <c>#orphan</c> has written its pid and returns it.</summary>
    // --- job 504: the reason ------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(null, false, true)]
    [InlineData("review", false, true)]
    [InlineData("merge", false, false)]
    [InlineData("cancel", false, false)]
    [InlineData(null, true, false)]
    public async Task Reason_IsTheSanitizedTextOfTheLastResult_OfAReviewRunOnly(string? request, bool auth, bool kept)
    {
        const string Planted = "ghp_PLANTEDsecret0123456789abcdefghijkl";
        const string Stderr = "STDERR-PLANTED";
        using Rig rig = new();
        FakeClaude.SetStderr(rig.Claude, Stderr);
        FakeClaude.SetStream(rig.Claude, Result(text: "first"),
            Result(text: auth ? "Please run /login " + Planted : "fetch failed\n" + Planted, isError: true));

        Assert.True(rig.Runner.TryStart(Alpha1 with { Request = request }));

        await rig.WaitForEnd("claude/Alpha-1");
        RunStatus run = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
        Assert.Equal(kept ? "fetch failed [redacted]" : null, run.Reason);
        Assert.Equal(auth ? RunStatus.Auth : RunStatus.Error, run.Result);
        foreach (string file in Directory.EnumerateFiles(rig.Watch.DataFolder))
        {
            string text = File.ReadAllText(file);
            Assert.DoesNotContain("PLANTED", text, StringComparison.Ordinal);
        }
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Reason_OfAResultThatIsNoValidText_IsNull_AndTheRunEndsAsUsual()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result(text: "first"),
            Result(text: "PLACEHOLDER").Replace("PLACEHOLDER", "\\ud800", StringComparison.Ordinal));

        Assert.True(rig.Runner.TryStart(Alpha1));

        await rig.WaitForEnd("claude/Alpha-1");
        RunStatus run = rig.Watch.Status.Current.Runs["claude/Alpha-1"];
        Assert.Null(run.Reason);
        Assert.Equal(RunStatus.Ok, run.Result);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Reason_IsKeptForThe20NewestRunsOnly()
    {
        using Rig rig = new();
        rig.Watch.Status.Update(status => status with
        {
            Runs = status.Runs.AddRange(Enumerable.Range(1, 20).Select(number => KeyValuePair.Create(
                "claude/Alpha-" + (100 + number),
                new RunStatus { EndedAt = rig.Watch.Clock.GetUtcNow().AddHours(-number), Reason = "r" + number }))),
        });
        FakeClaude.SetStream(rig.Claude, Result(text: "newest"));

        Assert.True(rig.Runner.TryStart(Alpha1));

        await rig.WaitForEnd("claude/Alpha-1");
        ImmutableSortedDictionary<string, RunStatus> runs = rig.Watch.Status.Current.Runs;
        Assert.Equal(21, runs.Count);
        Assert.Equal("newest", runs["claude/Alpha-1"].Reason);
        Assert.Equal("r19", runs["claude/Alpha-119"].Reason);
        Assert.Null(runs["claude/Alpha-120"].Reason);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Retried_IsSetByARetry_KeptForTheHead_AndGoneForANewHead()
    {
        using Rig rig = new();
        FakeClaude.SetStream(rig.Claude, Result());
        List<bool> retried = [];

        foreach (ReviewPick pick in new[]
        {
            Alpha1, Alpha1 with { Retry = true, Request = "review" }, Alpha1 with { Request = "review" },
            Alpha1 with { HeadSha = WatcherRig.ShaB },
        })
        {
            Assert.True(rig.Runner.TryStart(pick));
            await rig.WaitForEnd("claude/Alpha-1");
            rig.Watch.Clock.Advance(TimeSpan.FromHours(1));
            retried.Add(rig.Watch.Status.Current.Runs["claude/Alpha-1"].Retried);
        }

        Assert.Equal([false, true, true, false], retried);
        Assert.Null(rig.Watch.Status.Current.Runs["claude/Alpha-1"].Failed);
    }

    private static async Task<int> WaitForTheOrphan(Rig rig)
    {
        await WatcherRig.WaitFor(() => Task.FromResult(FakeClaude.OrphanPid(rig.Claude) is not null),
            "the orphan to write its pid");
        return FakeClaude.OrphanPid(rig.Claude)!.Value;
    }

    /// <summary>Kills the orphan of <c>#orphan</c> by its pid while it still sleeps (before the release, so the pid
    /// cannot have been reused yet), then lets it exit in case the kill missed it, so no process outlives the
    /// test.</summary>
    private static void EndTheOrphan(Rig rig)
    {
        if (FakeClaude.OrphanPid(rig.Claude) is int pid)
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
                process.Kill();
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                or Win32Exception)
            {
                // Already gone.
            }
        }

        FakeClaude.ReleaseOrphan(rig.Claude);
    }

    /// <summary>Blocks the start hook until the fake claude has written its pid (it then waits on stdin, which only
    /// the monitor closes), so the test can check that exactly that process is killed (a bounded wait for that
    /// state, not a delay).</summary>
    private static void WaitForTheStart(Rig rig)
    {
        WatcherRig.WaitFor(() => Task.FromResult(FakeClaude.StartedPid(rig.Claude) is not null),
            "the fake claude logged its start").GetAwaiter().GetResult();
    }

    // --- helpers ---------------------------------------------------------------------------------

    private static string Result(double cost = 0.25, bool isError = false, string text = "done",
        string? subtype = null, string usage = "{\"claude-sonnet-4-5\":{\"inputTokens\":1}}", string extra = "")
    {
        return "{\"type\":\"result\",\"subtype\":" + JsonSerializer.Serialize(subtype ?? (isError ? "error" : "success"))
            + ",\"is_error\":" + (isError ? "true" : "false")
            + ",\"result\":" + JsonSerializer.Serialize(text)
            + ",\"total_cost_usd\":" + cost.ToString(CultureInfo.InvariantCulture)
            + ",\"modelUsage\":" + usage + extra + "}";
    }

    private static string RateLimit(double five, double seven, string state, string resetsAt)
    {
        string Window(double utilization)
        {
            return "{\"utilization\":" + utilization.ToString(CultureInfo.InvariantCulture)
                + ",\"resetsAt\":" + resetsAt + "}";
        }

        return "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"" + state + "\",\"unifiedWindows\":{"
            + "\"five_hour\":" + Window(five) + ",\"seven_day\":" + Window(seven) + "}}}";
    }

    private static void NotExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static void Repoint(string link, string target)
    {
        string next = link + ".next";
        File.CreateSymbolicLink(next, target);
        File.Move(next, link, overwrite: true);
    }

    private static string Real(string path)
    {
        string full = Path.GetFullPath(path);
        return full.StartsWith("/private/var/", StringComparison.Ordinal) ? full["/private".Length..] : full;
    }

    /// <summary>A <see cref="WatcherRig"/> with <c>enabled</c> on, a <see cref="FakeClaude"/> (in
    /// <c>&lt;folder&gt;/claude-bin</c>, calls to <c>&lt;folder&gt;/claude-calls.jsonl</c>) as
    /// <c>claudePath</c>, and a <see cref="ClaudeReviewRunner"/> on the rig's stores, clock and an
    /// <see cref="UpdateLock"/> in the data folder.</summary>
    private sealed class Rig : IDisposable
    {
        /// <param name="readVariable">The runner's environment reader (<see cref="ClaudeReviewRunner.ReadVariable"/>);
        /// <c>null</c> keeps the real process environment.</param>
        /// <param name="afterProcessStart">The runner's <see cref="ClaudeReviewRunner.AfterProcessStart"/> hook;
        /// <c>null</c> keeps the no-op.</param>
        /// <param name="ghFolder">Where the runner looks <c>gh</c> up; <c>null</c> writes a fake <c>gh</c> of the rig.</param>
        /// <param name="afterOutputRead">The runner's <see cref="ClaudeReviewRunner.AfterOutputRead"/> hook;
        /// <c>null</c> keeps the no-op.</param>
        public Rig(TimeSpan? timeout = null, Func<string, string?>? readVariable = null,
            Action? afterProcessStart = null, string? ghFolder = null, Action? afterOutputRead = null)
        {
            Watch = new WatcherRig();
            CallsFile = Path.Combine(Watch.Folder, "claude-calls.jsonl");
            Claude = FakeClaude.Write(Path.Combine(Watch.Folder, "claude-bin"), CallsFile);
            Watch.Change("{\"enabled\":true,\"claudePath\":" + JsonSerializer.Serialize(Claude) + "}");
            GhFolder = ghFolder ?? Path.Combine(Watch.Folder, "gh-bin");
            if (ghFolder is null)
            {
                Gh = FakeGit.WriteGh(GhFolder);
            }

            Lock = new UpdateLock(Watch.DataFolder);
            Runner = new ClaudeReviewRunner(Watch.Settings, Watch.Status, Watch.Ledger, Watch.Clock, Lock,
                timeout ?? TimeSpan.FromSeconds(ClaudeReviewRunner.DefaultTimeoutSeconds))
            {
                ReadVariable = readVariable ?? Environment.GetEnvironmentVariable,
                AfterProcessStart = afterProcessStart ?? (() => { }),
                AfterOutputRead = afterOutputRead ?? (() => { }),
                SearchPath = GhFolder,
            };
        }

        public WatcherRig Watch { get; }

        /// <summary>The update lock in the rig's data folder.</summary>
        public UpdateLock Lock { get; }

        public string CallsFile { get; }

        public string Claude { get; }

        /// <summary>The folder the runner looks <c>gh</c> up in.</summary>
        public string GhFolder { get; }

        /// <summary>The fake <c>gh</c> in <see cref="GhFolder"/> (empty when the test gave its own folder).</summary>
        public string Gh { get; } = "";

        public ClaudeReviewRunner Runner { get; }

        public IReadOnlyList<JsonElement> Calls()
        {
            return FakeJobPy.Calls(CallsFile);
        }

        /// <summary>Waits until <c>runs[key].endedAt</c> is set and <c>IsBusy</c> is false.</summary>
        public Task WaitForEnd(string key)
        {
            return WatcherRig.WaitFor(() => Task.FromResult(
                Watch.Status.Current.Runs.TryGetValue(key, out RunStatus? run)
                && run.EndedAt is not null
                && !Runner.IsBusy), "runs[" + key + "].endedAt is set");
        }

        public void Dispose()
        {
            Runner.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            Runner.Dispose();
            Watch.Dispose();
        }
    }
}
