using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Both real programs, started as they are built (<c>docs/worker-link.md</c>): the page server as <c>dotnet
/// PRWatch.dll</c>, which starts the worker itself. With <see cref="RemoteWorkerHttpsTests"/> the only test
/// class that opens a port: a free one on <c>127.0.0.1</c>. Everything around them is a stand-in in the test's own temp
/// folder: the factory root with a fake <c>job.py</c>, <c>claude</c>, <c>git</c>, <c>gh</c>, the data folder and the home
/// folder. Every process whose command line names that folder is killed at the end.</summary>
public sealed class TwoProgramsTests : IAsyncLifetime
{
    private const string Result =
        "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"done\",\"total_cost_usd\":0.1}";

    private const string RunKey = "claude/Alpha-1";

    /// <summary>The upper bound of every wait: starting two programs takes a second or two.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    /// <summary>What the page server has for stopping the worker and a running review (AC-12).</summary>
    private static readonly TimeSpan StopBound = TimeSpan.FromSeconds(10);

    private readonly string folder =
        Path.Combine(Path.GetTempPath(), "prwatch-two-" + Guid.NewGuid().ToString("N"));

    private readonly StringBuilder output = new();

    private readonly HttpClient client = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly int port = FreePort();

    private string root = "";

    private string claude = "";

    private Process page = null!;

    private string DataFolder => Path.Combine(folder, "data", "PRWatch");

    private string TokenFile => Path.Combine(DataFolder, "access-token");

    private string ClaudeCalls => Path.Combine(folder, "claude-calls.jsonl");

    private string RequestFile => Path.Combine(root, "factory", "prs", "Alpha-1", RequestWriter.FileName);

    public async Task InitializeAsync()
    {
        Arrange();
        StartPage();
        await WaitFor(() => Task.FromResult(File.Exists(TokenFile) && new FileInfo(TokenFile).Length > 0),
            "the token file");
        client.BaseAddress = new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ReadToken());
        await WaitForThePr();
    }

    public Task DisposeAsync()
    {
        Stopwatch watch = Stopwatch.StartNew();
        // Whatever this test started: the page server first, so that it starts no new worker meanwhile.
        page.Kill();
        page.WaitForExit();
        while (Mine() is { Count: > 0 } left && watch.Elapsed < Bound)
        {
            foreach (Row row in left)
            {
                Signal("KILL", row.Pid);
            }
        }

        page.Dispose();
        client.Dispose();
        Directory.Delete(folder, recursive: true);
        return Task.CompletedTask;
    }

    /// <summary>AC-1, AC-2, AC-6, AC-7.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task ReviewTap_IsRunByTheWorker_WhichListensNowhere_AndTheTokenShowsNowhere()
    {
        FakeClaude.SetStream(claude, "#wait", Result);
        int worker = WorkerPid();

        await TapReview(HttpStatusCode.OK);
        int run = await WaitForTheRun();

        Assert.Equal(worker, ParentOf(run));
        Assert.Equal([worker], Rows().Where(row => row.Parent == page.Id).Select(row => row.Pid));
        Assert.Equal("", Capture("lsof", "-nP", "-a", "-p", Text(worker), "-iTCP", "-sTCP:LISTEN", "-t"));
        Assert.Equal(Text(page.Id), Capture("lsof", "-nP", "-a", "-p", Text(page.Id), "-iTCP:" + Text(port),
            "-sTCP:LISTEN", "-t").Trim());

        FakeClaude.Release(claude);
        await WaitFor(async () => (await Run())?["endedAt"] is not null, "the end of the run");
        // The run is judged by the next poll, which is minutes away.
        Assert.Equal(RunStatus.Ok, (await Run())?["result"]?.GetValue<string>());

        string token = ReadToken();
        foreach (string route in new[]
        {
            PrWatchApp.StatusRoute, PrWatchApp.PrsRoute, PrWatchApp.LimitsRoute, PrWatchApp.SettingsRoute,
            PrWatchApp.UpdateResultRoute, "/health",
        })
        {
            Assert.DoesNotContain(token, await client.GetStringAsync(route), StringComparison.Ordinal);
        }

        string started = Environment(worker);
        Assert.Contains("PATH=" + ChildEnvironment.FixedPath, started, StringComparison.Ordinal);
        Assert.Contains("HOME=" + folder, started, StringComparison.Ordinal);
        Assert.DoesNotContain("PRWATCH_TEST_MARKER", started, StringComparison.Ordinal);
        Assert.DoesNotContain(token, started, StringComparison.Ordinal);
        Assert.Contains("--TokenFile=" + TokenFile, started, StringComparison.Ordinal);
        // The positive control: the same listing shows the page server's own environment.
        Assert.Contains("PRWATCH_TEST_MARKER", Environment(page.Id), StringComparison.Ordinal);
        Assert.DoesNotContain(token, Output(), StringComparison.Ordinal);
    }

    /// <summary>AC-3, AC-11.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task KilledWorker_IsReported_AndStartsAgain_WithoutTheOldRun()
    {
        FakeClaude.SetStream(claude, "#wait", Result);
        int worker = WorkerPid();
        await TapReview(HttpStatusCode.OK);
        int run = await WaitForTheRun();
        File.Delete(RequestFile);

        Signal("KILL", worker);
        await WaitFor(async () => await Code(PrWatchApp.PrsRoute) == HttpStatusCode.ServiceUnavailable, "the 503");
        // This tap has to arrive before the new worker connects, at least the starter's first delay (1 s) from the kill.
        // A 200 here after the test process stalled that long is the test's timing; WorkerConnectionTests covers the
        // refusal without a clock.
        await TapReview(HttpStatusCode.ServiceUnavailable);
        Assert.False(File.Exists(RequestFile));

        await WaitFor(async () => await Code(PrWatchApp.PrsRoute) == HttpStatusCode.OK, "the new worker");
        Assert.NotEqual(worker, WorkerPid());
        Assert.DoesNotContain(run, Mine().Select(row => row.Pid));
        await WaitFor(async () => (await Run())?["result"]?.GetValue<string>() == RunStatus.Stopped,
            "the stopped run");
        Assert.False(Path.Exists(Path.Combine(DataFolder, ".update.lock")));
        Assert.Single(FakeJobPy.Calls(ClaudeCalls));
        Assert.False(File.Exists(RequestFile));
    }

    /// <summary>AC-4, AC-12.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("TERM")]
    [InlineData("KILL")]
    public async Task StoppedPageServer_TakesTheWorkerAndTheRunWithIt(string signal)
    {
        FakeClaude.SetStream(claude, "#wait", Result);
        int worker = WorkerPid();
        await TapReview(HttpStatusCode.OK);
        int run = await WaitForTheRun();
        Assert.Superset(new HashSet<int> { worker, run }, Mine().Select(row => row.Pid).ToHashSet());

        Stopwatch watch = Stopwatch.StartNew();
        Signal(signal, page.Id);
        await WaitFor(() => Task.FromResult(Mine().Count == 0), "the end of every program");

        Assert.True(signal != "TERM" || watch.Elapsed < StopBound, "stopped after " + watch.Elapsed);
        Assert.False(Path.Exists(Path.Combine(DataFolder, ".update.lock")));
    }

    /// <summary>Job 1059, AC-2, AC-7, AC-15: with a set address the real worker dials it and nothing else, refuses a
    /// certificate it doesn't trust, still listens nowhere and shows its key nowhere.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task WorkerWithASetAddress_LeavesThisPage_AndRefusesAnUntrustedCertificate()
    {
        int worker = WorkerPid();
        using TlsFront front = new(target: null, "localhost");
        RemoteFiles files = new(DataFolder);
        files.ReadOrMakeKey()!.Dispose();
        Assert.True(files.SaveTarget(PageAddress.Read("https://localhost:" + Text(front.Port))!, "studio"));

        await WaitFor(() => Task.FromResult(front.Ended > 1), "two tries at the set address");
        await WaitFor(async () => await Code(PrWatchApp.PrsRoute) == HttpStatusCode.ServiceUnavailable, "the 503");

        Assert.Equal(0, front.Received);
        Assert.Equal(worker, WorkerPid());
        Assert.Equal("", Capture("lsof", "-nP", "-a", "-p", Text(worker), "-iTCP", "-sTCP:LISTEN", "-t"));
        string started = Environment(worker);
        Assert.Contains("--TokenFile=" + TokenFile, started, StringComparison.Ordinal);
        foreach (string line in File.ReadAllLines(Path.Combine(DataFolder, RemoteFiles.KeyFileName)))
        {
            Assert.DoesNotContain(line, started, StringComparison.Ordinal);
            Assert.DoesNotContain(line, Output(), StringComparison.Ordinal);
        }

        Assert.DoesNotContain(ReadToken(), Output(), StringComparison.Ordinal);

        // Without the address it comes back to this machine's page.
        Assert.True(files.RemoveTarget());
        await WaitFor(async () => await Code(PrWatchApp.PrsRoute) == HttpStatusCode.OK, "the worker on this page");
        Assert.Equal(worker, WorkerPid());
    }

    /// <summary>Job 1083, AC-3: the real command beside a running worker, which takes the new paths up and starts the new
    /// program.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task PathsCommand_ChangesTheProgramOfARunningWorker()
    {
        int worker = WorkerPid();
        string game = TestFactoryRoot.CreateGame(folder);
        string calls = Path.Combine(folder, "new-claude-calls.jsonl");
        string program = FakeClaude.Write(Path.Combine(folder, "new claude"), calls);
        FakeClaude.SetStream(program, Result);

        (int refused, _) = await RunPaths("n", "--claude-program", program);
        Assert.Equal(1, refused);
        (int saved, string text) = await RunPaths("y", "--claude-program", program, "--game-root", game);
        Assert.True(saved == 0, text);
        Assert.Contains("  old: " + claude + "\n  new: " + program + "\n", text, StringComparison.Ordinal);

        await WaitFor(
            async () =>
            {
                JsonNode view = JsonNode.Parse(await client.GetStringAsync(PrWatchApp.SettingsRoute))!;
                return view["claudePath"]?.GetValue<string>() == program
                    && view["roots"]!["game"]!["path"]?.GetValue<string>() == game;
            },
            "the new paths in the running worker");
        Assert.Equal(worker, WorkerPid());

        await TapReview(HttpStatusCode.OK);
        await WaitFor(() => Task.FromResult(File.Exists(calls)), "the run of the new program");
        Assert.False(File.Exists(ClaudeCalls));
    }

    /// <summary>Runs <c>dotnet PRWatch.Worker.dll paths</c> on this test's data folder with one line of input.</summary>
    private async Task<(int ExitCode, string Output)> RunPaths(string answer, params string[] options)
    {
        ProcessStartInfo start = new(ProgramPath.Find("dotnet", System.Environment.GetEnvironmentVariable("PATH") ?? "")!)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            WorkingDirectory = folder,
        };
        foreach (string argument in (string[])[Path.Combine(AppContext.BaseDirectory, "PRWatch.Worker.dll"),
            PathsCommand.Name, .. options, "--TokenFile", TokenFile])
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Clear();
        start.Environment["HOME"] = folder;
        start.Environment["TMPDIR"] = Path.Combine(folder, "tmp");
        start.Environment["PATH"] = "/usr/bin:/bin";
        using Process process = Process.Start(start)!;
        Task<string> text = process.StandardOutput.ReadToEndAsync();
        await process.StandardInput.WriteLineAsync(answer);
        process.StandardInput.Close();
        // DisposeAsync kills a command that hangs: its command line names the test's folder.
        await process.WaitForExitAsync().WaitAsync(Bound);
        return (process.ExitCode, await text);
    }

    // --- the stand-ins ---------------------------------------------------------------------------

    private void Arrange()
    {
        Directory.CreateDirectory(folder);
        root = TestFactoryRoot.Create(folder);
        string tools = FakeJobPy.Write(root, Path.Combine(folder, "poll-calls.jsonl"));
        // Not trusted, so only a tap starts a run.
        string pr = WatcherRig.Pr("Alpha", 1, trusted: false).ToJsonString();
        FakeJobPy.SetOutput(root, "{\"prs\":[" + pr + "],\"skipped\":[]}");
        // As the real job.py: a request file that no run has taken up yet shows in the poll.
        string script = Path.Combine(tools, "job.py");
        File.WriteAllText(script, $$"""
            import json, os
            REQUEST = {{JsonSerializer.Serialize(RequestFile)}}
            OUTPUT = {{JsonSerializer.Serialize(Path.Combine(tools, "poll-output.json"))}}
            with open(OUTPUT, encoding="utf-8") as f:
                polled = json.load(f)
            open_request = os.path.exists(REQUEST) and not os.path.exists({{JsonSerializer.Serialize(ClaudeCalls)}})
            polled["prs"][0]["request"] = "review" if open_request else None
            with open(OUTPUT, "w", encoding="utf-8") as f:
                json.dump(polled, f)

            """.ReplaceLineEndings("\n") + File.ReadAllText(script));
        claude = FakeClaude.Write(Path.Combine(folder, "claude-bin"), ClaudeCalls);
        FakeGit.Write(Path.Combine(folder, "tools"));
        WriteGh();
        foreach (string project in new[] { "Alpha", "Beta" })
        {
            // A .git file is enough for the repository check: the fake git doesn't read it.
            File.WriteAllText(Path.Combine(root, project, ".git"), "");
        }

        Directory.CreateDirectory(Path.Combine(folder, "tmp"));
        UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(Path.GetDirectoryName(DataFolder)!);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(DataFolder, mode);
        }

        JsonObject settings = new()
        {
            ["enabled"] = true,
            ["factoryRoot"] = root,
            ["claudePath"] = claude,
            ["quietMinutes"] = 0,
        };
        File.WriteAllText(Path.Combine(DataFolder, SettingsStore.FileName), settings.ToJsonString());
    }

    /// <summary>A <c>gh</c> that knows one repository with PR 1, its labels and their events, and accepts every other
    /// call.</summary>
    private void WriteGh()
    {
        string python = PollRunner.FindPython() ?? throw new InvalidOperationException("no python3");
        FakeGit.WriteGh(Path.Combine(folder, "tools"), $$"""
            #!{{python}}
            import json, os, sys, urllib.parse
            from datetime import datetime, timezone
            from email.utils import format_datetime
            STATE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "gh-state.json")
            HEAD = "{{WatcherRig.ShaA}}"
            args = sys.argv[1:]
            sys.stdin.read()
            if args[:2] != ["api", "--include"]:
                sys.exit(0)
            method, path = args[5], args[6].split("?")[0].replace("repos/{owner}/{repo}/", "")
            fields = dict(item.split("=", 1) for item in args[8::2])
            state = {"labels": {}, "on": [], "events": []}
            if os.path.exists(STATE):
                with open(STATE, encoding="utf-8") as f:
                    state = json.load(f)
            now = datetime.now(timezone.utc)
            name = urllib.parse.unquote(path.rsplit("/", 1)[-1])
            status, body = 200, {}
            def event(kind, label):
                state["events"].append({"id": len(state["events"]) + 1, "event": kind, "label": {"name": label},
                    "created_at": now.strftime("%Y-%m-%dT%H:%M:%SZ")})
            if path == "pulls/1":
                body = {"html_url": "https://github.com/owner/repo/pull/1", "head": {"sha": HEAD} }
            elif path == "issues/1/events":
                body = state["events"]
            elif path == "issues/1/labels":
                if method == "POST":
                    label = fields["labels[]"]
                    if label not in state["on"]:
                        state["on"].append(label)
                        event("labeled", label)
                body = [{"name": item, "description": state["labels"][item]} for item in state["on"]]
            elif path.startswith("issues/1/labels/"):
                if name in state["on"]:
                    state["on"].remove(name)
                    event("unlabeled", name)
                else:
                    status = 404
            elif path == "labels":
                state["labels"][fields["name"]] = fields["description"]
            elif path.startswith("labels/") and name in state["labels"]:
                if method == "PATCH":
                    state["labels"][name] = fields["description"]
                body = {"name": name, "description": state["labels"][name]}
            else:
                status = 404
            with open(STATE + ".new", "w", encoding="utf-8") as f:
                json.dump(state, f)
            os.replace(STATE + ".new", STATE)
            print("HTTP/2.0 %d Text" % status)
            print("Date: " + format_datetime(now, usegmt=True))
            print()
            print(json.dumps(body))
            sys.exit(0 if status == 200 else 1)
            """);
    }

    private void StartPage()
    {
        string dotnet = ProgramPath.Find("dotnet", System.Environment.GetEnvironmentVariable("PATH") ?? "")
            ?? throw new InvalidOperationException("dotnet was not found on PATH.");
        ProcessStartInfo start = new(dotnet)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = folder,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "PRWatch.dll"));
        start.ArgumentList.Add("--TokenFile=" + TokenFile);
        start.ArgumentList.Add("--FactoryRoot=" + root);
        start.ArgumentList.Add("--Port=" + Text(port));
        start.ArgumentList.Add("--ToolPath");
        start.ArgumentList.Add(Path.Combine(folder, "tools"));
        // Nothing of the environment the tests run in, and no DOTNET_ROOT.
        start.Environment.Clear();
        start.Environment["HOME"] = folder;
        start.Environment["TMPDIR"] = Path.Combine(folder, "tmp");
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["PRWATCH_TEST_MARKER"] = "1";
        page = Process.Start(start)!;
        page.OutputDataReceived += (_, line) => Append(line.Data);
        page.ErrorDataReceived += (_, line) => Append(line.Data);
        page.BeginOutputReadLine();
        page.BeginErrorReadLine();
    }

    // --- the page's API --------------------------------------------------------------------------

    private Task WaitForThePr()
    {
        return WaitFor(
            async () =>
            {
                if (await Code(PrWatchApp.PrsRoute) != HttpStatusCode.OK)
                {
                    return false;
                }

                return (await client.GetStringAsync(PrWatchApp.PrsRoute)).Contains(
                    WatcherRig.ShaA, StringComparison.Ordinal);
            },
            "the pull request on the page");
    }

    private async Task<HttpStatusCode?> Code(string route)
    {
        try
        {
            using HttpResponseMessage response = await client.GetAsync(route);
            return response.StatusCode;
        }
        catch (HttpRequestException)
        {
            // Not listening yet.
            return null;
        }
    }

    private async Task TapReview(HttpStatusCode expected)
    {
        JsonObject body = new()
        {
            ["root"] = "claude",
            ["project"] = "Alpha",
            ["number"] = 1,
            ["headSha"] = WatcherRig.ShaA,
            ["consent"] = true,
        };
        using StringContent content = new(body.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(PrWatchApp.ReviewRoute, content);
        string answer = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, answer);
        if (expected == HttpStatusCode.ServiceUnavailable)
        {
            Assert.Equal("{\"error\":\"worker_not_running\"}", answer);
        }
    }

    private async Task<JsonNode?> Run()
    {
        return JsonNode.Parse(await client.GetStringAsync(PrWatchApp.StatusRoute))!["runs"]?[RunKey];
    }

    /// <summary>The pid of the fake <c>claude</c> once it has recorded its call.</summary>
    private async Task<int> WaitForTheRun()
    {
        await WaitFor(() => Task.FromResult(FakeJobPy.Calls(ClaudeCalls).Count == 1), "the review run");
        return FakeClaude.StartedPid(claude)!.Value;
    }

    // --- processes -------------------------------------------------------------------------------

    private int WorkerPid()
    {
        return Rows().Single(row => row.Parent == page.Id).Pid;
    }

    private static int ParentOf(int pid)
    {
        return Rows().Single(row => row.Pid == pid).Parent;
    }

    /// <summary>The running processes whose command line names this test's folder.</summary>
    private List<Row> Mine()
    {
        return [.. Rows().Where(row => row.Command.Contains(folder, StringComparison.Ordinal))];
    }

    private static List<Row> Rows()
    {
        List<Row> rows = [];
        foreach (string line in Capture("ps", "-A", "-ww", "-o", "pid=,ppid=,stat=,command=").Split('\n'))
        {
            string[] parts = line.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
            // A process that has ended and waits to be reaped is gone.
            if (parts.Length == 4 && !parts[2].StartsWith('Z'))
            {
                rows.Add(new Row(int.Parse(parts[0], CultureInfo.InvariantCulture),
                    int.Parse(parts[1], CultureInfo.InvariantCulture), parts[3]));
            }
        }

        return rows;
    }

    /// <summary>The command line and environment of a running process.</summary>
    private static string Environment(int pid)
    {
        string process = "/proc/" + Text(pid);
        return OperatingSystem.IsLinux()
            ? (File.ReadAllText(process + "/cmdline") + File.ReadAllText(process + "/environ"))
                .Replace('\0', ' ')
            : Capture("ps", "-E", "-ww", "-o", "command=", "-p", Text(pid));
    }

    private static void Signal(string signal, int pid)
    {
        Capture("kill", "-" + signal, Text(pid));
    }

    /// <summary>The output of a system tool; its exit code doesn't matter here.</summary>
    private static string Capture(string tool, params string[] arguments)
    {
        ProcessStartInfo start = new(ProgramPath.Find(tool, ChildEnvironment.FixedPath)
            ?? throw new InvalidOperationException(tool + " was not found."))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string text = process.StandardOutput.ReadToEnd();
        error.GetAwaiter().GetResult();
        process.WaitForExit();
        return text;
    }

    // --- helpers ---------------------------------------------------------------------------------

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string Text(int number)
    {
        return number.ToString(CultureInfo.InvariantCulture);
    }

    private string ReadToken()
    {
        return File.ReadAllText(TokenFile).Trim();
    }

    private void Append(string? line)
    {
        lock (output)
        {
            output.AppendLine(line);
        }
    }

    private string Output()
    {
        lock (output)
        {
            return output.ToString();
        }
    }

    private async Task WaitFor(Func<Task<bool>> condition, string what)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(watch.Elapsed < Bound, "timed out waiting for " + what + "\n" + Output());
            await Task.Delay(50);
        }
    }

    private sealed record Row(int Pid, int Parent, string Command);
}
