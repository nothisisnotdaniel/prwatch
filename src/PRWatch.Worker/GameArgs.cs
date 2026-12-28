using System.Globalization;
using System.Text.RegularExpressions;

namespace PRWatch;

/// <summary>The fixed argument list of the headless <c>/game pr</c> run of a GameFactory root, in the same flag
/// order as <see cref="ClaudeArgs.Argv"/> but with its own prompt, lists and system prompt: it never reuses or falls
/// back to the <c>claude</c> kind's lists. GameFactory has no file holding these lists yet, so
/// <c>GameArgsTests</c> pins every list and the order; change them only together with that test.</summary>
internal static partial class GameArgs
{
    /// <summary>The deny rule that keeps a trusted clean round from merging on its own: GameFactory's
    /// <c>job.py pr merge</c> never reads <c>FACTORY_PR_AUTOMERGE</c>, so only this rule enforces PRWatch's
    /// per-root auto-merge setting for a game run. It denies every command with <c>merge</c> anywhere after
    /// <c>job.py pr</c>, so the quoted (<c>pr "merge"</c>), spaced (<c>pr  merge</c>) and option-first
    /// (<c>pr --project P merge</c>) forms are denied too; the allow rule only lets commands that start
    /// <c>python3 factory/tools/job.py pr </c> through. None of the game skill's other <c>job.py pr</c> commands
    /// (poll, sync, fetch, scope, reuse, request, test, git, comment, clean) holds <c>merge</c>, unless a project
    /// name or a path the run passes does. A word split by quotes (<c>mer"ge"</c>) still passes a text
    /// rule.</summary>
    public const string MergeRule = "Bash(*job.py pr*merge*)";

    /// <summary>The <c>--append-system-prompt</c> text: <see cref="ClaudeArgs.Headless"/> with its fourth sentence
    /// (git and reading files) extended by the rule for <c>--go</c>; every other sentence is the same, word for
    /// word.</summary>
    public const string Headless =
        "Nobody is at the keyboard: this is a headless run. Never use AskUserQuestion. "
        + "Run each shell command on its own: no ;, &&, || or pipes, and no cd; read the exit code from the tool result. "
        + "Run git only through `python3 factory/tools/job.py pr git`, and read files with the Read and Grep tools. "
        + "Pass --go only as the skill says, built from the JSON `job.py pr request` printed. "
        + "Consent and merges come only from the request file that `job.py pr request` reads; never add "
        + "--trusted-by-user. When a step needs a decision from the user that the skill does not settle (for example "
        + "consent to run the tests of a PR whose author has no write access), do not decide it yourself: stop that PR, "
        + "run no further step for it, and say why in your final message.";

    /// <summary>The <c>-p</c> prompt for PR <paramref name="number"/> of <paramref name="project"/>.</summary>
    public static string Prompt(string project, int number)
    {
        ArgumentNullException.ThrowIfNull(project);
        return "/game pr --headless --project " + project + " " + number.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The allowed rules: Write and Edit reach only that PR's round folders, and no rule reads a job
    /// folder (the game skill reads none). Throws for a repo name that is not <c>[A-Za-z0-9._-]+</c> or only dots
    /// and for a number below 1.</summary>
    public static IReadOnlyList<string> AllowedTools(string repo, int number)
    {
        if (repo is null || !SafeRepo().IsMatch(repo) || repo.Trim('.').Length == 0)
        {
            throw new ArgumentException("unsafe repo name for a permission rule", nameof(repo));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        string rounds = "factory/prs/" + repo + "-" + number.ToString(CultureInfo.InvariantCulture) + "/round-*/*";
        return
        [
            "Bash(python3 factory/tools/job.py pr *)",
            "Read(factory/prs/**)",
            "Write(" + rounds + ")",
            "Edit(" + rounds + ")",
            "Agent",
        ];
    }

    /// <summary>The deny rules: consent and the headless and auto-merge variables never by flag or environment,
    /// and <see cref="MergeRule"/> unless the run may merge (<paramref name="mayMerge"/>: it was handed a
    /// <c>merge</c> request with a Merge tap for its head, or the root's auto-merge rule lets it merge). No <c>--go</c> rule: the game skill's
    /// merge tap path runs <c>pr merge --go &lt;n&gt;:&lt;headSha&gt;</c>, which job.py checks against its own
    /// used-request log.</summary>
    public static IReadOnlyList<string> DisallowedTools(bool mayMerge)
    {
        List<string> rules =
        [
            "Bash(*--trusted-by-user*)",
            "Bash(*FACTORY_PR_HEADLESS*)",
            "Bash(*FACTORY_PR_AUTOMERGE*)",
        ];
        if (!mayMerge)
        {
            rules.Add(MergeRule);
        }

        return rules;
    }

    /// <summary>The argv for PR <paramref name="number"/> of <paramref name="project"/>, in
    /// <see cref="ClaudeArgs.Argv"/>'s flag order; the budget is written with the invariant culture. Throws for a
    /// model <see cref="ClaudeArgs.IsModel"/> refuses, for an unsafe project or number, and if an element were a
    /// <see cref="ClaudeArgs.ForbiddenFlags"/> flag. <paramref name="earlierRounds"/> adds only
    /// <see cref="EarlierRounds.Sentence"/> to the system prompt.</summary>
    public static IReadOnlyList<string> Argv(string claude, string project, int number, string model, double budget,
        string prsDir, bool mayMerge, bool earlierRounds = false)
    {
        ArgumentNullException.ThrowIfNull(claude);
        ArgumentNullException.ThrowIfNull(prsDir);
        if (!ClaudeArgs.IsModel(model))
        {
            throw new ArgumentException("invalid model name", nameof(model));
        }

        IReadOnlyList<string> allowed = AllowedTools(project, number);
        List<string> argv =
        [
            claude, "-p", Prompt(project, number), "--model", model, "--output-format", "stream-json", "--verbose",
            "--no-session-persistence", "--permission-mode", "dontAsk", "--permission-prompts", "none",
            "--max-budget-usd", budget.ToString(CultureInfo.InvariantCulture), "--append-system-prompt",
            ClaudeArgs.SystemPrompt(Headless, earlierRounds),
            "--add-dir", prsDir, "--allowedTools", .. allowed, "--disallowedTools", .. DisallowedTools(mayMerge),
        ];
        if (argv.Any(item => ClaudeArgs.ForbiddenFlags.Contains(item, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException("forbidden flag");
        }

        return argv;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeRepo();
}
