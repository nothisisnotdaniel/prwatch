using System.Text.RegularExpressions;

namespace PRWatch.Tests;

/// <summary>The headless argument list of a <c>game</c> root's run (job 574). GameFactory has no file holding these
/// lists yet, so this test is their pin: every list below is a literal, shared with no constant of the code.</summary>
public sealed class GameArgsTests
{
    private const string Headless =
        "Nobody is at the keyboard: this is a headless run. Never use AskUserQuestion. "
        + "Run each shell command on its own: no ;, &&, || or pipes, and no cd; read the exit code from the tool result. "
        + "Run git only through `python3 factory/tools/job.py pr git`, and read files with the Read and Grep tools. "
        + "Pass --go only as the skill says, built from the JSON `job.py pr request` printed. "
        + "Consent and merges come only from the request file that `job.py pr request` reads; never add "
        + "--trusted-by-user. When a step needs a decision from the user that the skill does not settle (for example "
        + "consent to run the tests of a PR whose author has no write access), do not decide it yourself: stop that PR, "
        + "run no further step for it, and say why in your final message.";

    private static readonly string[] AllowedKessa1 =
    [
        "Bash(python3 factory/tools/job.py pr *)",
        "Read(factory/prs/**)",
        "Write(factory/prs/Kessa-1/round-*/*)",
        "Edit(factory/prs/Kessa-1/round-*/*)",
        "Agent",
    ];

    private static readonly string[] Disallowed =
    [
        "Bash(*--trusted-by-user*)",
        "Bash(*FACTORY_PR_HEADLESS*)",
        "Bash(*FACTORY_PR_AUTOMERGE*)",
        "Bash(*job.py pr*merge*)",
    ];

    private static readonly string[] Forbidden =
        ["--dangerously-skip-permissions", "--bare", "--allow-dangerously-skip-permissions"];

    // --- AC-1 ------------------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public void IsReady_IsTrueForBothKindsOfTheTable_AndFalseForAnyOtherText()
    {
        Assert.True(RootKinds.IsReady("game"));
        Assert.True(RootKinds.IsReady("claude"));
        Assert.False(RootKinds.IsReady(""));
        Assert.False(RootKinds.IsReady(null));
        Assert.False(RootKinds.IsReady("Game"));
        Assert.False(RootKinds.IsReady("other"));
    }

    // --- AC-2 ------------------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public void Argv_IsTheGameArgv_ElementByElement_WithTheMergeDenyRule()
    {
        string[] expected =
        [
            "/x/claude", "-p", "/game pr --headless --project Kessa 1", "--model", "sonnet",
            "--output-format", "stream-json", "--verbose",
            "--no-session-persistence", "--permission-mode", "dontAsk", "--permission-prompts", "none",
            "--max-budget-usd", "2", "--append-system-prompt", Headless, "--add-dir", "D",
            "--allowedTools", .. AllowedKessa1, "--disallowedTools", .. Disallowed,
        ];

        Assert.Equal(expected, GameArgs.Argv("/x/claude", "Kessa", 1, "sonnet", 2, "D", mayMerge: false));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void Argv_ThatMayMerge_LeavesOutOnlyTheMergeDenyRule()
    {
        string[] expected =
        [
            "/x/claude", "-p", "/game pr --headless --project Kessa 1", "--model", "sonnet",
            "--output-format", "stream-json", "--verbose",
            "--no-session-persistence", "--permission-mode", "dontAsk", "--permission-prompts", "none",
            "--max-budget-usd", "2", "--append-system-prompt", Headless, "--add-dir", "D",
            "--allowedTools", .. AllowedKessa1, "--disallowedTools", .. Disallowed[..3],
        ];

        Assert.Equal(expected, GameArgs.Argv("/x/claude", "Kessa", 1, "sonnet", 2, "D", mayMerge: true));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void Headless_IsTheLiteral_AndKeepsEveryOtherSentenceOfTheClaudeText()
    {
        Assert.Equal(Headless, GameArgs.Headless);
        string added = "Pass --go only as the skill says, built from the JSON `job.py pr request` printed. ";
        Assert.Equal(ClaudeArgs.Headless, GameArgs.Headless.Replace(added, "", StringComparison.Ordinal));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void AllowedAndDisallowedTools_AreTheLiterals()
    {
        Assert.Equal(AllowedKessa1, GameArgs.AllowedTools("Kessa", 1));
        Assert.Equal(Disallowed, GameArgs.DisallowedTools(mayMerge: false));
        Assert.Equal(Disallowed[..3], GameArgs.DisallowedTools(mayMerge: true));
        Assert.Equal("/game pr --headless --project Kessa 12", GameArgs.Prompt("Kessa", 12));
    }

    // --- AC-3 ------------------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("a b")]
    public void AllowedTools_ThrowsForAnUnsafeRepo(string repo)
    {
        Assert.Throws<ArgumentException>(() => GameArgs.AllowedTools(repo, 1));
        Assert.Throws<ArgumentException>(() => GameArgs.Argv("/x/claude", repo, 1, "sonnet", 2, "D", false));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void AllowedTools_ThrowsForNumberZero()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => GameArgs.AllowedTools("Kessa", 0));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("-x")]
    [InlineData("")]
    [InlineData("so net")]
    [InlineData("--dangerously-skip-permissions")]
    public void Argv_ThrowsForAModelIsModelRefuses(string model)
    {
        Assert.False(ClaudeArgs.IsModel(model));
        Assert.Throws<ArgumentException>(() => GameArgs.Argv("/x/claude", "Kessa", 1, model, 2, "D", false));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(false)]
    [InlineData(true)]
    public void Argv_NeverHoldsAClaudeRule_AGoRule_AJobRule_OrAForbiddenFlag(bool mayMerge)
    {
        IReadOnlyList<string> argv = GameArgs.Argv("/x/claude", "Kessa", 1, "sonnet", 2, "D", mayMerge);

        Assert.DoesNotContain(argv, item => item.Contains("/factory pr", StringComparison.Ordinal));
        Assert.DoesNotContain("Bash(*--go*)", argv);
        Assert.DoesNotContain(argv, item => item.Contains("Read(factory/jobs/", StringComparison.Ordinal));
        Assert.DoesNotContain(argv, item => Forbidden.Contains(item, StringComparer.Ordinal));
        Assert.DoesNotContain(argv, item => ClaudeArgs.ForbiddenFlags.Contains(item, StringComparer.Ordinal));
        Assert.DoesNotContain(ClaudeArgs.Headless, argv);
    }

    // --- round 2: the merge deny rule covers every form of pr merge the allow rule lets through ----

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("python3 factory/tools/job.py pr merge --project Kessa 1")]
    [InlineData("python3 factory/tools/job.py pr merge --project Kessa 1 --go 1:" + WatcherRig.ShaA)]
    [InlineData("python3 factory/tools/job.py pr \"merge\" --project Kessa 1")]
    [InlineData("python3 factory/tools/job.py pr 'merge' --project Kessa 1")]
    [InlineData("python3 factory/tools/job.py pr  merge --project Kessa 1")]
    [InlineData("python3 factory/tools/job.py pr\tmerge --project Kessa 1")]
    [InlineData("python3 factory/tools/job.py pr --project Kessa merge 1")]
    [InlineData("python3 factory/tools/job.py pr --project=Kessa merge 1")]
    public void MergeRule_DeniesEveryFormOfPrMerge(string command)
    {
        Assert.True(Matches("Bash(*job.py pr*merge*)", command));
        Assert.True(Matches(GameArgs.MergeRule, command));
    }

    /// <summary>The game skill's other <c>job.py pr</c> commands (GameFactory <c>main</c>,
    /// <c>.claude/skills/game/</c>) stay allowed and are not denied.</summary>
    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("python3 factory/tools/job.py pr poll")]
    [InlineData("python3 factory/tools/job.py pr sync --project Kessa")]
    [InlineData("python3 factory/tools/job.py pr fetch --project Kessa 1")]
    [InlineData("python3 factory/tools/job.py pr scope --project Kessa 1")]
    [InlineData("python3 factory/tools/job.py pr reuse --project Kessa 1")]
    [InlineData("python3 factory/tools/job.py pr request --project Kessa 1")]
    [InlineData("python3 factory/tools/job.py pr test --project Kessa 1")]
    [InlineData("python3 factory/tools/job.py pr git --project Kessa 1 log --since-prev")]
    [InlineData("python3 factory/tools/job.py pr git --project Kessa 1 diff --stat")]
    [InlineData("python3 factory/tools/job.py pr git --project Kessa 1 show " + WatcherRig.ShaA)]
    [InlineData("python3 factory/tools/job.py pr comment --project Kessa 1 --file factory/prs/Kessa-1/round-2/comment.md")]
    [InlineData("python3 factory/tools/job.py pr clean --project Kessa 1")]
    public void MergeRule_LeavesTheGameSkillsOtherPrCommands(string command)
    {
        Assert.True(Matches("Bash(python3 factory/tools/job.py pr *)", command));
        IReadOnlyList<string> denied = GameArgs.DisallowedTools(mayMerge: false);
        Assert.DoesNotContain(denied, rule => Matches(rule, command));
    }

    /// <summary>A <c>Bash(...)</c> rule as a glob over the whole command: <c>*</c> is any text, everything else is
    /// literal.</summary>
    private static bool Matches(string rule, string command)
    {
        Assert.StartsWith("Bash(", rule, StringComparison.Ordinal);
        Assert.EndsWith(")", rule, StringComparison.Ordinal);
        string glob = rule[5..^1];
        string pattern = "\\A" + string.Join(".*", glob.Split('*').Select(Regex.Escape)) + "\\z";
        return Regex.IsMatch(command, pattern, RegexOptions.Singleline);
    }

    // --- round 2: a merge request lifts the deny only with a Merge tap for the pick's head --------

    [NotWindowsFact(SkipReasons.Reviews)]
    public void IsMergeTapForHead_NeedsAMergeRequest_AndAMergeTapOfTheSameRootAndHead()
    {
        ReviewPick pick = new("game", "Kessa", 1, WatcherRig.ShaA, true, "merge");
        TapStatus tap = new() { Root = "game", Action = "merge", HeadSha = WatcherRig.ShaA, At = FakeClock.DefaultNow };

        Assert.True(ClaudeReviewRunner.IsMergeTapForHead(pick, tap));
        Assert.False(ClaudeReviewRunner.IsMergeTapForHead(pick, null));
        Assert.False(ClaudeReviewRunner.IsMergeTapForHead(pick, tap with { HeadSha = WatcherRig.ShaB }));
        Assert.False(ClaudeReviewRunner.IsMergeTapForHead(pick, tap with { Action = "review" }));
        Assert.False(ClaudeReviewRunner.IsMergeTapForHead(pick, tap with { Root = "claude" }));
        Assert.False(ClaudeReviewRunner.IsMergeTapForHead(pick with { Request = "review" }, tap));
        Assert.False(ClaudeReviewRunner.IsMergeTapForHead(pick with { Request = null }, tap));
    }

    // --- the runner builds the argv by kind ------------------------------------------------------

    /// <summary>Job 1078: only a review gets the sentence about the earlier rounds, for both kinds.</summary>
    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("claude", null, true)]
    [InlineData("claude", "review", true)]
    [InlineData("claude", "merge", false)]
    [InlineData("claude", "cancel", false)]
    [InlineData("game", null, true)]
    [InlineData("game", "review", true)]
    [InlineData("game", "merge", false)]
    public void BuildArgv_WithEarlierRounds_AddsOnlyTheSentence_ToAReview(string root, string? request, bool added)
    {
        ReviewPick pick = new(root, "Kessa", 1, WatcherRig.ShaA, true, request);
        IReadOnlyList<string> plain = ClaudeReviewRunner.BuildArgv(pick, "/x/claude", "sonnet", 2, "D", false, null)!;

        IReadOnlyList<string> argv =
            ClaudeReviewRunner.BuildArgv(pick, "/x/claude", "sonnet", 2, "D", false, null, earlierRounds: true)!;

        int prompt = plain.ToList().IndexOf("--append-system-prompt") + 1;
        string expected = plain[prompt] + (added ? " " + EarlierRounds.Sentence : "");
        Assert.Equal(plain.Select((item, index) => index == prompt ? expected : item), argv);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void BuildArgv_TakesEachKindsOwnArgv_AndNoneForAnyOtherKind()
    {
        ReviewPick claude = new("claude", "Kessa", 1, WatcherRig.ShaA, true, null);
        ReviewPick game = claude with { Root = "game" };
        TapStatus tap = new() { Root = "game", Action = "merge", HeadSha = WatcherRig.ShaA, At = FakeClock.DefaultNow };
        IReadOnlyList<string> denied = GameArgs.Argv("/x/claude", "Kessa", 1, "sonnet", 2, "D", mayMerge: false);
        IReadOnlyList<string> lifted = GameArgs.Argv("/x/claude", "Kessa", 1, "sonnet", 2, "D", mayMerge: true);

        Assert.Equal(ClaudeArgs.Argv("/x/claude", "Kessa", 1, "sonnet", 2, "D"),
            ClaudeReviewRunner.BuildArgv(claude, "/x/claude", "sonnet", 2, "D", autoMerge: false, tap: null));
        Assert.Equal(denied, ClaudeReviewRunner.BuildArgv(game, "/x/claude", "sonnet", 2, "D", false, null));
        Assert.Equal(lifted, ClaudeReviewRunner.BuildArgv(game, "/x/claude", "sonnet", 2, "D", true, null));
        Assert.Equal(lifted, ClaudeReviewRunner.BuildArgv(game with { Request = "merge" }, "/x/claude", "sonnet", 2,
            "D", false, tap));
        Assert.Equal(denied, ClaudeReviewRunner.BuildArgv(game with { Request = "merge" }, "/x/claude", "sonnet", 2,
            "D", false, null));
        Assert.Equal(denied, ClaudeReviewRunner.BuildArgv(game with { Request = "merge" }, "/x/claude", "sonnet", 2,
            "D", false, tap with { HeadSha = WatcherRig.ShaB }));
        Assert.Equal(denied, ClaudeReviewRunner.BuildArgv(game with { Request = "review" }, "/x/claude", "sonnet", 2,
            "D", false, tap with { Action = "review" }));
        Assert.Null(ClaudeReviewRunner.BuildArgv(claude with { Root = "Game" }, "/x/claude", "sonnet", 2, "D", true,
            tap));
        Assert.Null(ClaudeReviewRunner.BuildArgv(claude with { Root = "other" }, "/x/claude", "sonnet", 2, "D", true,
            tap));
    }
}
