using System.Globalization;
using System.Text.RegularExpressions;

namespace PRWatch;

/// <summary>The fixed argument list of the headless <c>claude</c> run, byte-equal to
/// <c>factory/tools/prwatch_smoke.py</c> (factory <c>develop</c>, commit <c>2c54b80</c>): <c>claude_argv</c>,
/// <c>allowed_tools</c>, <c>DISALLOWED_TOOLS</c>, <c>HEADLESS</c> and <c>FORBIDDEN</c>. A test pins every list and
/// the order; change them only together with <c>prwatch_smoke.py</c>.</summary>
internal static partial class ClaudeArgs
{
    /// <summary><c>DISALLOWED_TOOLS</c>: consent and merges only through a request file or PRWatch's own
    /// settings, never by flag or by environment.</summary>
    public static readonly string[] DisallowedTools =
    [
        "Bash(*--trusted-by-user*)",
        "Bash(*FACTORY_PR_HEADLESS*)",
        "Bash(*FACTORY_PR_AUTOMERGE*)",
        "Bash(*--go*)",
    ];

    /// <summary><c>FORBIDDEN</c>: flags no argument list may ever hold.</summary>
    public static readonly string[] ForbiddenFlags =
    [
        "--dangerously-skip-permissions",
        "--bare",
        "--allow-dangerously-skip-permissions",
    ];

    /// <summary><c>HEADLESS</c>, the <c>--append-system-prompt</c> text.</summary>
    public const string Headless =
        "Nobody is at the keyboard: this is a headless run. Never use AskUserQuestion. "
        + "Run each shell command on its own: no ;, &&, || or pipes, and no cd; read the exit code from the tool result. "
        + "Run git only through `python3 factory/tools/job.py pr git`, and read files with the Read and Grep tools. "
        + "Consent and merges come only from the request file that `job.py pr request` reads; never add "
        + "--trusted-by-user. When a step needs a decision from the user that the skill does not settle (for example "
        + "consent to run the tests of a PR whose author has no write access), do not decide it yourself: stop that PR, "
        + "run no further step for it, and say why in your final message.";

    /// <summary>The <c>-p</c> prompt for PR <paramref name="number"/> of <paramref name="project"/>.</summary>
    public static string Prompt(string project, int number)
    {
        ArgumentNullException.ThrowIfNull(project);
        return "/factory pr --headless --project " + project + " " + number.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary><c>allowed_tools(repo, number, job)</c>: Write and Edit reach only that PR's round folders. With
    /// <paramref name="job"/> (the factory job whose reviews <c>pr reuse</c> checks) one more rule reads that job's
    /// folder, and nothing else. Throws for a repo name that is not <c>[A-Za-z0-9._-]+</c> or only dots, for a
    /// number below 1 and for a job that is not a job id (<see cref="PrRules.IsJobId"/>).</summary>
    public static IReadOnlyList<string> AllowedTools(string repo, int number, string? job = null)
    {
        if (repo is null || !SafeRepo().IsMatch(repo) || repo.Trim('.').Length == 0)
        {
            throw new ArgumentException("unsafe repo name for a permission rule", nameof(repo));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        if (job is not null && !PrRules.IsJobId(job))
        {
            throw new ArgumentException("not a job id for a permission rule", nameof(job));
        }

        string rounds = "factory/prs/" + repo + "-" + number.ToString(CultureInfo.InvariantCulture) + "/round-*/*";
        List<string> rules =
        [
            "Bash(python3 factory/tools/job.py pr *)",
            "Read(factory/prs/**)",
            "Write(" + rounds + ")",
            "Edit(" + rounds + ")",
            "Agent",
        ];
        if (job is not null)
        {
            rules.Add("Read(factory/jobs/" + job + "/**)");
        }

        return rules;
    }

    /// <summary>True for a model name that can follow <c>--model</c>: letters, digits and <c>._:[]-</c>, not
    /// starting with <c>-</c>, at most 100 characters.</summary>
    public static bool IsModel(string? model)
    {
        return model is not null && ModelPattern().IsMatch(model);
    }

    /// <summary><c>claude_argv(claude, model, budget, prs)</c> for PR <paramref name="number"/> of
    /// <paramref name="project"/>, with the Read rule of <paramref name="job"/> when it is not <c>null</c>
    /// (<see cref="AllowedTools"/>); the budget is written with the invariant culture. Throws for a model
    /// <see cref="IsModel"/> refuses, for a job that is not a job id, and if an element were a
    /// <see cref="ForbiddenFlags"/> flag. <paramref name="earlierRounds"/> adds only
    /// <see cref="EarlierRounds.Sentence"/> to the system prompt.</summary>
    public static IReadOnlyList<string> Argv(string claude, string project, int number, string model, double budget,
        string prsDir, string? job = null, bool earlierRounds = false)
    {
        ArgumentNullException.ThrowIfNull(claude);
        ArgumentNullException.ThrowIfNull(prsDir);
        if (!IsModel(model))
        {
            throw new ArgumentException("invalid model name", nameof(model));
        }

        IReadOnlyList<string> allowed = AllowedTools(project, number, job);
        List<string> argv =
        [
            claude, "-p", Prompt(project, number), "--model", model, "--output-format", "stream-json", "--verbose",
            "--no-session-persistence", "--permission-mode", "dontAsk", "--permission-prompts", "none",
            "--max-budget-usd", budget.ToString(CultureInfo.InvariantCulture), "--append-system-prompt",
            SystemPrompt(Headless, earlierRounds),
            "--add-dir", prsDir, "--allowedTools", .. allowed, "--disallowedTools", .. DisallowedTools,
        ];
        if (argv.Any(item => ForbiddenFlags.Contains(item, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException("forbidden flag");
        }

        return argv;
    }

    /// <summary>The <c>--append-system-prompt</c> text of a run.</summary>
    internal static string SystemPrompt(string headless, bool earlierRounds)
    {
        return earlierRounds ? headless + " " + EarlierRounds.Sentence : headless;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeRepo();

    [GeneratedRegex(@"\A[A-Za-z0-9._:\[\]][A-Za-z0-9._:\[\]-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ModelPattern();
}
