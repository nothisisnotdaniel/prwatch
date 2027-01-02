using System.Globalization;
using System.Text.Json;

namespace PRWatch.Tests;

/// <summary>Program 6, <c>gh api</c>, with a fake <c>gh</c> that gives the answers of its folder in order.</summary>
public sealed class GitHubCallsTests : IDisposable
{
    private const string Label = "prwatch: my pi 3f2a91bc";

    private const string Escaped = "prwatch%3A%20my%20pi%203f2a91bc";

    private const string Description = "3f2a91bc-0000-4000-8000-000000000001 #1 2026-11-26T10:00:00Z";

    private static readonly DateTimeOffset Date = new(2026, 11, 26, 9, 58, 57, TimeSpan.Zero);

    private readonly string folder = Path.Combine(Path.GetTempPath(), "prwatch-gh-" + Guid.NewGuid().ToString("N"));

    private readonly string bin;

    private readonly FakeClock clock = new(FakeClock.DefaultNow);

    private readonly GitHubPlace place;

    private readonly GitHubCalls calls;

    private int answers;

    public GitHubCallsTests()
    {
        bin = Path.Combine(folder, "bin");
        string root = TestFactoryRoot.Create(folder);
        File.WriteAllText(Path.Combine(root, "Alpha", ".git"), "");
        place = new GitHubPlace(root, "Alpha");
        string python = PollRunner.FindPython() ?? throw new InvalidOperationException("no python3");
        FakeGit.WriteGh(bin, $$"""
            #!{{python}}
            import json, os, sys, time
            HERE = os.path.dirname(os.path.abspath(__file__))
            calls = os.path.join(HERE, "gh-calls.jsonl")
            line = {"argv": sys.argv[1:], "cwd": os.getcwd(), "env": dict(os.environ), "stdin": sys.stdin.read()}
            with open(calls, "a", encoding="utf-8") as f:
                f.write(json.dumps(line) + "\n")
            with open(calls, encoding="utf-8") as f:
                number = len(f.readlines())
            if os.path.exists(os.path.join(HERE, "hang")):
                with open(os.path.join(HERE, "gh-started"), "w") as f:
                    f.write(str(os.getpid()))
                time.sleep(600)
            print("MARKER-STDERR", file=sys.stderr, flush=True)
            with open(os.path.join(HERE, "answer-%d" % number), "rb") as f:
                code, _, output = f.read().partition(b"\n")
            sys.stdout.buffer.write(output)
            sys.stdout.flush()
            sys.exit(int(code))
            """);
        calls = new GitHubCalls(clock, bin) { ReadVariable = name => name == "HOME" ? "/fake/home" : null };
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task EachCall_HasItsFixedArguments()
    {
        for (int call = 1; call <= 10; call++)
        {
            Answer("[]", call > 7 ? 201 : 200);
        }

        await calls.ReadLabelAsync(place, Label, default);
        await calls.ReadPullAsync(place, 12, default);
        await calls.ReadLabelsAsync(place, 12, default);
        await calls.ReadEventsAsync(place, 12, default);
        await calls.ReadCommentsAsync(place, 12, default);
        await calls.ReadPushesAsync(place, default);
        await calls.ReadLoginAsync(place, default);
        Assert.True(await calls.CreateLabelAsync(place, Label, Description, default));
        Assert.True(await calls.AddLabelAsync(place, 12, Label, default));
        Assert.True(await calls.DescribeLabelAsync(place, Label, Description, default));

        string[] expected =
        [
            "GET|repos/{owner}/{repo}/labels/" + Escaped,
            "GET|repos/{owner}/{repo}/pulls/12",
            "GET|repos/{owner}/{repo}/issues/12/labels?per_page=100&page=1",
            "GET|repos/{owner}/{repo}/issues/12/events?per_page=100&page=1",
            "GET|repos/{owner}/{repo}/issues/12/comments?per_page=10&page=1",
            "GET|repos/{owner}/{repo}/activity?per_page=100",
            "GET|user",
            "POST|repos/{owner}/{repo}/labels|--raw-field|name=" + Label + "|--raw-field|description=" + Description,
            "POST|repos/{owner}/{repo}/issues/12/labels|--raw-field|labels[]=" + Label,
            "PATCH|repos/{owner}/{repo}/labels/" + Escaped + "|--raw-field|description=" + Description,
        ];
        Assert.Equal(expected.Select(item => "api|--include|--hostname|github.com|--method|" + item), Argvs());
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Remove_HasItsFixedArguments_AndRunsInTheRepoWithOnlyTheFixedEnvironment()
    {
        Answer("[]");

        Assert.True(await calls.RemoveLabelAsync(place, 12, Label, default));

        JsonElement call = Assert.Single(FakeGit.Calls(bin, "gh"));
        Assert.Equal(["api|--include|--hostname|github.com|--method|DELETE|repos/{owner}/{repo}/issues/12/labels/" + Escaped],
            Argvs());
        Assert.EndsWith(Path.Combine(Path.GetFileName(folder), "root", "Alpha"), call.GetProperty("cwd").GetString()!,
            StringComparison.Ordinal);
        Assert.Equal("", call.GetProperty("stdin").GetString());
        Dictionary<string, string> environment = new(FakeGit.ExpectedVariables(Path.Combine(bin, "gh")))
        {
            ["HOME"] = "/fake/home",
            ["TMPDIR"] = Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
            ["PATH"] = PollRunner.FixedPath,
        };
        FakeGit.AssertEnvironment(call.GetProperty("env"), environment);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Answers_AreRead()
    {
        Answer("{\"name\":\"" + Label + "\",\"description\":null,\"color\":\"ededed\"}");
        Assert.Equal(new GitHubLabel(Label, ""), (await calls.ReadLabelAsync(place, Label, default))?.Label);
        Answer("{\"html_url\":\"https://github.com/owner/repo/pull/1\",\"head\":{\"sha\":\"" + WatcherRig.ShaA + "\"}}");
        Assert.Equal(new GitHubPull(WatcherRig.Url(1), WatcherRig.ShaA), await calls.ReadPullAsync(place, 1, default));
        Answer("[{\"id\":1,\"event\":\"closed\",\"created_at\":\"2026-11-26T10:00:00Z\"},{\"id\":2,\"event\":\"unlabeled\","
            + "\"label\":{\"name\":\"x\"},\"created_at\":\"2026-11-26T10:00:00Z\"}]");
        Assert.Equal([new GitHubLabelEvent(2, false, "x", FakeClock.DefaultNow)],
            await calls.ReadEventsAsync(place, 1, default));
        Answer("[{\"id\":3,\"user\":null,\"body\":null,\"created_at\":\"2026-11-26T10:00:00Z\"},{\"id\":4,"
            + "\"user\":{\"login\":\"me\"},\"body\":\"text\",\"created_at\":\"2026-11-26T10:00:00Z\"}]");
        Assert.Equal(
            [new GitHubComment(3, "", FakeClock.DefaultNow, ""), new GitHubComment(4, "me", FakeClock.DefaultNow, "text")],
            await calls.ReadCommentsAsync(place, 1, default));
        Answer("[{\"after\":\"" + WatcherRig.ShaA + "\",\"timestamp\":\"2026-11-26T10:00:00Z\"}]");
        Assert.Equal([new GitHubPush(WatcherRig.ShaA, FakeClock.DefaultNow)], await calls.ReadPushesAsync(place, default));
        Answer("{\"login\":\"me\"}");
        Assert.Equal("me", await calls.ReadLoginAsync(place, default));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task ALabelThatIsNotThere_IsAnAnswer_AndNothingElseIs()
    {
        for (int i = 0; i < 4; i++)
        {
            Answer("{\"message\":\"Not Found\"}", 404, exit: 1);
        }

        Assert.Equal(new GitHubLabelAnswer(null), await calls.ReadLabelAsync(place, Label, default));
        Assert.True(await calls.RemoveLabelAsync(place, 1, Label, default));
        Assert.False(await calls.AddLabelAsync(place, 1, Label, default));
        Assert.Null(await calls.ReadPullAsync(place, 1, default));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Pages_AreReadToTheLast_WithTheTimeOfTheFirst()
    {
        Answer("[{\"name\":\"a\",\"description\":\"\"}]", more: true);
        Answer("[{\"name\":\"b\",\"description\":\"\"}]", date: Date.AddMinutes(1));

        GitHubLabels? labels = await calls.ReadLabelsAsync(place, 1, default);

        Assert.Equal(["a", "b"], labels?.Labels.Select(label => label.Name));
        Assert.Equal(Date, labels?.Now);
        Assert.EndsWith("&page=2", Argvs()[1], StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TooManyPages_OrOneThatFails_GiveNoList(bool fails)
    {
        for (int page = 1; page <= GitHubCalls.MaxPages; page++)
        {
            Answer("[]", fails && page == 2 ? 500 : 200, exit: fails && page == 2 ? 1 : 0, more: true);
        }

        Assert.Null(await calls.ReadLabelsAsync(place, 1, default));

        Assert.Equal(fails ? 2 : GitHubCalls.MaxPages, Argvs().Count);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("")]
    [InlineData("gh: no network\n")]
    [InlineData("HTTP/2.0 200 OK\r\nDate: Thu, 26 Nov 2026 09:58:57 GMT\r\n")]
    [InlineData("HTTP/2.0 200 OK\r\n\r\n{\"login\":\"me\"}")]
    [InlineData("HTTP/2.0 200 OK\r\nDate: today\r\n\r\n{\"login\":\"me\"}")]
    [InlineData("HTTP/2.0 200 OK\r\nDate: Thu, 26 Nov 2026 09:58:57 GMT\r\n\r\nno json")]
    [InlineData("HTTP/2.0 200 OK\r\nDate: Thu, 26 Nov 2026 09:58:57 GMT\r\n\r\n{\"login\":1}")]
    [InlineData("HTTP/2.0 200 OK\r\nDate: Thu, 26 Nov 2026 09:58:57 GMT\r\n\r\n[]")]
    public async Task OutputThatIsNoAnswer_GivesNothing(string output)
    {
        Raw(0, output);

        Assert.Null(await calls.ReadLoginAsync(place, default));
        Assert.Single(Argvs());
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(200, 1)]
    [InlineData(500, 0)]
    [InlineData(500, 1)]
    [InlineData(302, 0)]
    public async Task AStatusOrAnExitCodeOfAFailure_GivesNothing(int status, int exit)
    {
        Answer("{\"login\":\"me\"}", status, exit);
        Answer("{}", status, exit);

        Assert.Null(await calls.ReadLoginAsync(place, default));
        Assert.False(await calls.AddLabelAsync(place, 1, Label, default));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task OutputPastItsLimit_GivesNothing()
    {
        string body = "{\"login\":\"me\"}";
        Answer(body + new string(' ', GitHubCalls.MaxAnswerBytes));
        Answer("[]" + new string(' ', GitHubCalls.MaxAnswerBytes));

        Assert.Null(await calls.ReadLoginAsync(place, default));
        Assert.NotNull(await calls.ReadCommentsAsync(place, 1, default));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACallThatHangs_IsKilled_AtItsTimeLimitOrWhenTheWorkerStops(bool timeout)
    {
        File.WriteAllText(Path.Combine(bin, "hang"), "");
        using CancellationTokenSource stop = new();
        Task<bool> call = calls.AddLabelAsync(place, 1, Label, stop.Token);
        await WatcherRig.WaitFor(() => Task.FromResult(FakeGit.Started(bin, "gh") is { Length: 1 }), "the hanging gh");
        int pid = FakeGit.Started(bin, "gh")![0];

        if (timeout)
        {
            clock.Advance(GitHubCalls.Timeout - TimeSpan.FromSeconds(1));
            Assert.True(WatcherRig.IsRunning(pid));
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.False(await call.WaitAsync(WatcherRig.Bound));
        }
        else
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(WatcherRig.Bound));
        }

        Assert.False(WatcherRig.IsRunning(pid));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("no-gh")]
    [InlineData("no-repo")]
    public async Task WithoutGhOrTheRepoFolder_NothingRuns(string what)
    {
        if (what == "no-gh")
        {
            File.Delete(Path.Combine(bin, "gh"));
        }

        GitHubPlace asked = what == "no-repo" ? place with { Project = "Beta" } : place;

        Assert.Null(await calls.ReadLoginAsync(asked, default));
        Assert.False(await calls.AddLabelAsync(asked, 1, Label, default));
        Assert.Empty(FakeGit.Calls(bin, "gh"));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task ANumberThatIsNoPrNumber_IsRefused()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => calls.ReadPullAsync(place, 0, default));
        Assert.Empty(FakeGit.Calls(bin, "gh"));
    }

    /// <summary>AC-12: whatever reads GitHub's text has nothing to log it with.</summary>
    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("GitHubCalls")]
    [InlineData("ReviewTag")]
    [InlineData("EarlierRounds")]
    [InlineData("TagLabel")]
    public void TheReadersOfGitHubText_HaveNoLogAndNoConsole(string type)
    {
        string source = RepoFiles.Read("src/PRWatch.Worker/" + type + ".cs");

        Assert.DoesNotContain("ILogger", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Console.", source, StringComparison.Ordinal);
    }

    private void Answer(string body, int status = 200, int exit = 0, bool more = false, DateTimeOffset? date = null)
    {
        string link = more
            ? "Link: <https://api.github.com/x?page=2>; rel=\"next\", <https://api.github.com/x?page=9>; rel=\"last\"\r\n"
            : "Link: <https://api.github.com/x?page=1>; rel=\"prev\"\r\n";
        Raw(exit, "HTTP/2.0 " + status.ToString(CultureInfo.InvariantCulture) + " Text\r\nX-Other: 1\r\nDate: "
            + (date ?? Date).ToString("r", CultureInfo.InvariantCulture) + "\r\n" + link + "\r\n" + body);
    }

    private void Raw(int exit, string output)
    {
        answers++;
        File.WriteAllText(Path.Combine(bin, "answer-" + answers.ToString(CultureInfo.InvariantCulture)),
            exit.ToString(CultureInfo.InvariantCulture) + "\n" + output);
    }

    private List<string> Argvs()
    {
        return [.. FakeGit.Calls(bin, "gh").Select(call =>
            string.Join('|', call.GetProperty("argv").EnumerateArray().Select(item => item.GetString())))];
    }
}
