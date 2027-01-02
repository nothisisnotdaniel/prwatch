using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PRWatch.Tests;

/// <summary>The stored reason of a run (job 504): <see cref="RunReason"/> and how <see cref="StatusStore"/> loads
/// it.</summary>
public sealed class RunReasonTests
{
    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(" \n\t\u200b ", null)]
    [InlineData("pr fetch exits 9:\r\n  base  is main", "pr fetch exits 9: base is main")]
    [InlineData("a\u0000b\u001bc\u202ed\u2028e\u00e9f\ud83d\ude00g", "a b c d e f g")]
    [InlineData("the commit aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "the commit aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Sanitize_KeepsPrintableAscii_AndCollapsesSpaces(string? text, string? expected)
    {
        Assert.Equal(expected, RunReason.Sanitize(text));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("x ghp_PLANTED0 y", "x [redacted] y")]
    [InlineData("x gho_PLANTED0 y", "x [redacted] y")]
    [InlineData("x ghu_PLANTED0 y", "x [redacted] y")]
    [InlineData("x ghs_PLANTED0 y", "x [redacted] y")]
    [InlineData("x ghr_PLANTED0 y", "x [redacted] y")]
    [InlineData("x github_pat_PLANTED0 y", "x [redacted] y")]
    [InlineData("x sk-ant-api03-PLANTED0 y", "x [redacted] y")]
    [InlineData("x AKIAPLANTED0 y", "x [redacted] y")]
    [InlineData("x eyJPLANTED0.eyJPLANTED1.PLANTED-2 y", "x [redacted] y")]
    [InlineData("x -----BEGIN RSA PRIVATE KEY-----\nPLANTED\n-----END RSA PRIVATE KEY----- y", "x [redacted] y")]
    [InlineData("x -----BEGIN PRIVATE KEY-----\nPLANTED", "x [redacted]")]
    [InlineData("x Bearer PLANTED y", "x Bearer [redacted] y")]
    [InlineData("x https://PLANTED:PLANTED@host/a y", "x https://[redacted]@host/a y")]
    [InlineData("x https://PLANTED@host/a y", "x https://[redacted]@host/a y")]
    [InlineData("x https://u:PLANTED/PLANTED@host/a y", "x https://[redacted]@host/a y")]
    [InlineData("x token=PLANTED y", "x token=[redacted] y")]
    [InlineData("x SECRET : PLANTED y", "x SECRET : [redacted] y")]
    [InlineData("x password=\"PLANTED PLANTED\" y", "x password=[redacted] y")]
    [InlineData("x \"api_key\": \"PLANTED PLANTED\" y", "x \"api_key\": [redacted] y")]
    [InlineData("x Authorization: Basic PLANTED y", "x Authorization: [redacted]")]
    [InlineData("x Authorization: Bearer PLANTED y", "x Authorization: [redacted]")]
    [InlineData("x Authorization: ApiKey PLANTED, PLANTED y", "x Authorization: [redacted]")]
    [InlineData("x password=\"PLANTED PLANTED", "x password=[redacted]")]
    [InlineData("x password='PLANTED PLANTED", "x password=[redacted]")]
    [InlineData("x password=\"PLANTED PLANTED\\", "x password=[redacted]")]
    [InlineData("x \"api_key\": \"PLANTED\\\"PLANTED PLANTED\" y", "x \"api_key\": [redacted] y")]
    [InlineData("x token=[redacted]PLANTED y", "x token=[redacted] y")]
    [InlineData("x SECRET_ACCESS_KEY=PLANTED y", "x SECRET_ACCESS_KEY=[redacted] y")]
    [InlineData("x PLANTEDPLANTED+/_=-PLANTEDPLANTED0 y", "x [redacted] y")]
    [InlineData("x ghp_PLAN\u200bPLANTED0 y", "x [redacted] y")]
    [InlineData("x gh\u200bp_PLANTED0 y", "x [redacted] y")]
    [InlineData("x PLANTED1PLANTED2\u2060PLANTED3PLANTED4 y", "x [redacted] y")]
    public void Sanitize_RedactsSecrets(string text, string expected)
    {
        string? clean = RunReason.Sanitize(text);

        Assert.Equal(expected, clean);
        Assert.Equal(expected, RunReason.Sanitize(clean));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(280)]
    [InlineData(295)]
    [InlineData(299)]
    public void Sanitize_RedactsBeforeTheCap(int before)
    {
        string clean = RunReason.Sanitize(string.Concat(Enumerable.Repeat("- ", 150))[..before] + " ghp_PLANTED0123456789")!;

        Assert.DoesNotContain("gh", clean, StringComparison.Ordinal);
        Assert.True(clean.Length <= RunReason.MaxLength);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("a")]
    [InlineData("a ")]
    [InlineData("token=\" ")]
    [InlineData("://a:")]
    [InlineData("-----BEGIN ")]
    [InlineData("\u200b1a")]
    public void Sanitize_OfOneMebibyte_IsCapped(string unit)
    {
        string text = string.Concat(Enumerable.Repeat(unit, (1024 * 1024) / unit.Length));

        Assert.InRange(RunReason.Sanitize(text)!.Length, 1, RunReason.MaxLength);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void Patterns_AreNonBacktracking()
    {
        Assert.All(RunReason.Patterns, pattern => Assert.True(pattern.Options.HasFlag(RegexOptions.NonBacktracking)));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("\"fetch failed ghp_PLANTED0\"", "fetch failed [redacted]")]
    [InlineData("7", null)]
    [InlineData("{\"a\":1}", null)]
    [InlineData("\"\\ud800\"", null)]
    [InlineData("\" \"", null)]
    public void Load_SanitizesAStoredReasonAgain_AndAnUnusableOneIsNull_WithTheRestIntact(string reason, string? expected)
    {
        using WatcherRig rig = new();
        File.WriteAllText(Path.Combine(rig.DataFolder, "status.json"),
            "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\",\"runs\":{\"Alpha-1\":{\"headSha\":\"" + WatcherRig.ShaA
            + "\",\"endedAt\":\"2026-11-26T08:00:00.000Z\",\"result\":\"no_round\",\"failed\":true,\"retried\":true,"
            + "\"reason\":" + reason + "}}}");

        rig.Open();

        Assert.NotNull(rig.Status.Current.LastPoll);
        RunStatus run = rig.Status.Current.Runs["claude/Alpha-1"];
        Assert.Equal(expected, run.Reason);
        Assert.Equal(WatcherRig.ShaA, run.HeadSha);
        Assert.Equal(RunStatus.NoRound, run.Result);
        Assert.True(run.Failed);
        Assert.True(run.Retried);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void Load_KeepsThe20NewestReasons()
    {
        using WatcherRig rig = new();
        Status status = new()
        {
            Runs = Enumerable.Range(1, 21).ToImmutableSortedDictionary(
                number => "Alpha-" + number,
                number => new RunStatus { EndedAt = FakeClock.DefaultNow.AddHours(-number), Reason = "r" },
                StringComparer.Ordinal),
        };
        File.WriteAllBytes(Path.Combine(rig.DataFolder, "status.json"),
            JsonSerializer.SerializeToUtf8Bytes(status, PrWatchJson.FileOptions));

        rig.Open();

        Assert.Equal(21, rig.Status.Current.Runs.Count);
        Assert.Equal("claude/Alpha-21", Assert.Single(rig.Status.Current.Runs, run => run.Value.Reason is null).Key);
    }
}
