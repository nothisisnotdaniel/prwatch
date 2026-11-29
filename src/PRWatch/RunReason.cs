using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace PRWatch;

/// <summary>The short reason of a run: the text of its last <c>result</c> event, untrusted and possibly quoting PR
/// code, so it is stored only after <see cref="Sanitize"/>. It is only ever shown, never read for a decision.</summary>
internal static class RunReason
{
    public const int MaxLength = 300;

    /// <summary>How many runs keep their reason (the newest ones).</summary>
    public const int MaxStored = 20;

    public const string Redacted = "[redacted]";

    private const string SecretGroup = "v";

    private const string LongRunGroup = "long";

    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    /// <summary>The secret forms, all non-backtracking. The group <c>v</c>, when there is one, is the part to
    /// redact; the group <c>long</c> counts only with a digit in it.</summary>
    internal static IReadOnlyList<Regex> Patterns { get; } =
    [
        // A PEM block, also one that was cut off.
        new Regex(@"-----BEGIN .*?(?:-----END [A-Z0-9 ]*-----|\z)", Options | RegexOptions.Singleline),
        new Regex(@"(?:gh[pousr]_|github_pat_)[A-Za-z0-9_.-]+", Options),
        new Regex(@"sk-ant-[A-Za-z0-9_-]+", Options),
        new Regex(@"AKIA[A-Z0-9]+", Options),
        // A JWT, also one that was cut off.
        new Regex(@"eyJ[A-Za-z0-9_-]{5,}(?:\.[A-Za-z0-9_-]*)*", Options),
        new Regex(@"bearer[\s:=]+(?<v>\S+)", Options | RegexOptions.IgnoreCase),
        new Regex(@"://(?<v>[^\s/?#]+)@", Options),
        new Regex(@"://(?<v>[^\s/:@]*:[^\s@]*)@", Options),
        // The value after a key, with an auth scheme or further keys before it: quoted (escapes skipped, a quote that never
        // closes runs to the end) or up to the next space.
        new Regex(@"(?:token|secret|password|api[_-]?key|authorization)(?:[_-][A-Za-z0-9_-]*)?[\\""']*\s*[=:][=:>\s]*"
            + @"(?<v>(?:(?:basic|bearer|digest|token|[A-Za-z0-9_-]+[\\""']*[=:]+)\s+)*"
            + @"(?:\\?""(?:[^""\\]|\\.?)*(?:""\S*|\z)|'(?:[^'\\]|\\.?)*(?:'\S*|\z)|\S+))", Options | RegexOptions.IgnoreCase),
        // An authorization value has no known form or scheme, so everything after it goes.
        new Regex(@"authorization(?:[_-][A-Za-z0-9_-]*)?[\\""']*\s*[=:][=:>\s]*(?<v>\S.*)",
            Options | RegexOptions.IgnoreCase | RegexOptions.Singleline),
        new Regex(@"(?<long>[A-Za-z0-9+/_=-]{32,})", Options),
    ];

    /// <summary>The text as it may be stored, or <c>null</c>: everything but printable ASCII becomes a space and
    /// spaces collapse, then secrets become <c>[redacted]</c>, then it is cut to <see cref="MaxLength"/>. A secret
    /// that invisible characters split is redacted as a whole.</summary>
    public static string? Sanitize(string? text)
    {
        if (text is null)
        {
            return null;
        }

        string clean = Redact(Clean(RedactSplit(text)));
        if (clean.Length > MaxLength)
        {
            clean = clean[..MaxLength];
        }

        clean = clean.Trim();
        return clean.Length == 0 ? null : clean;
    }

    /// <summary><paramref name="runs"/> with at most <see cref="MaxStored"/> reasons, those of the runs that ended
    /// last; a run judged not failed, an <c>auth</c> run and a <c>merge</c> or <c>cancel</c> run have none.</summary>
    public static ImmutableSortedDictionary<string, RunStatus> Trim(ImmutableSortedDictionary<string, RunStatus> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        List<string> kept = [.. runs
            .Where(item => item.Value.Reason is not null && MayKeep(item.Value))
            .OrderByDescending(item => item.Value.EndedAt)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .Take(MaxStored)
            .Select(item => item.Key)];
        foreach ((string key, RunStatus run) in runs)
        {
            if (run.Reason is not null && !kept.Contains(key, StringComparer.Ordinal))
            {
                runs = runs.SetItem(key, run with { Reason = null });
            }
        }

        return runs;
    }

    private static bool MayKeep(RunStatus run)
    {
        return run.Failed is not false && run.Result != RunStatus.Auth && RunJudge.IsReview(run);
    }

    private static bool IsPrintable(char character)
    {
        return character is >= ' ' and <= '~';
    }

    private static string Clean(string text)
    {
        StringBuilder clean = new(text.Length);
        foreach (char character in text)
        {
            char next = IsPrintable(character) ? character : ' ';
            if (next != ' ' || (clean.Length > 0 && clean[^1] != ' '))
            {
                clean.Append(next);
            }
        }

        return clean.ToString().Trim();
    }

    /// <summary>Redacts the secrets that only show once the invisible and non-ASCII characters are left out (line
    /// breaks and tabs count as spaces).</summary>
    private static string RedactSplit(string text)
    {
        StringBuilder joined = new(text.Length);
        List<int> positions = new(text.Length);
        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            bool space = character is '\t' or '\n' or '\r';
            if (space || IsPrintable(character))
            {
                joined.Append(space ? ' ' : character);
                positions.Add(index);
            }
        }

        if (joined.Length == text.Length)
        {
            return text;
        }

        return Replace(text, [.. Secrets(joined.ToString())
            .Select(range => (positions[range.Start], positions[range.End - 1] + 1))]);
    }

    private static string Redact(string text)
    {
        return Replace(text, Secrets(text));
    }

    /// <summary>Where the secrets are (start, end), in the order of their start; overlapping and touching ones are
    /// one. All patterns see the same text, so one redaction never hides a part of another.</summary>
    private static List<(int Start, int End)> Secrets(string text)
    {
        List<(int Start, int End)> found = [];
        foreach (Regex pattern in Patterns)
        {
            for (Match match = pattern.Match(text); match.Success; match = match.NextMatch())
            {
                Group secret = match.Groups[SecretGroup];
                if (match.Groups[LongRunGroup].Success && !match.Value.Any(char.IsAsciiDigit))
                {
                    continue;
                }

                found.Add(secret.Success
                    ? (secret.Index, secret.Index + secret.Length)
                    : (match.Index, match.Index + match.Length));
            }
        }

        List<(int Start, int End)> merged = [];
        foreach ((int start, int end) in found.OrderBy(range => range.Start))
        {
            if (merged.Count > 0 && start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
            }
            else
            {
                merged.Add((start, end));
            }
        }

        return merged;
    }

    private static string Replace(string text, List<(int Start, int End)> ranges)
    {
        StringBuilder result = new(text.Length);
        int done = 0;
        foreach ((int start, int end) in ranges)
        {
            result.Append(text, done, start - done).Append(Redacted);
            done = end;
        }

        return result.Append(text, done, text.Length - done).ToString();
    }
}
