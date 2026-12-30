using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PRWatch.Tests;

/// <summary>Both real programs on Windows (job 1107), the sibling of <see cref="TwoProgramsTests"/>: started as
/// <c>docs/windows.md</c> says, from the build output, with the real python, git and gh of the machine. The factory root
/// with its <c>job.py</c> and the data folder are the test's own. It opens a free port on <c>127.0.0.1</c>. The programs
/// are ended with the page server, whose job they are in.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsTwoProgramsTests : IAsyncLifetime
{
    private const string PrTitle = "Gr\u00fc\u00dfe \u65e5\u672c \u2713";

    /// <summary>The upper bound of every wait.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly string folder =
        Path.Combine(Path.GetTempPath(), "prwatch-win-" + Guid.NewGuid().ToString("N"));

    private readonly StringBuilder output = new();

    private readonly HttpClient client = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly int port = FreePort();

    private string root = "";

    private string python = "";

    private Process? page;

    private string DataFolder => Path.Combine(folder, "data", "PRWatch");

    private string TokenFile => Path.Combine(DataFolder, "access-token");

    private string CallsFile => Path.Combine(folder, "calls.jsonl");

    private string Tools => Path.Combine(root, "factory", "tools");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(DataFolder)!);
        python = TestPrograms.Find("python") ?? throw new InvalidOperationException("python was not found on PATH.");
        root = TestFactoryRoot.Create(folder);
        client.BaseAddress = new Uri("http://127.0.0.1:" + Text(port));
        WriteJobPy();
        // A program that is no git, where Windows looks first for a program without a path when a poll works there.
        File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), Path.Combine(root, "git.exe"));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (page is not null)
        {
            // Its job ends the worker and everything below it.
            page.Kill();
            await page.WaitForExitAsync().WaitAsync(Bound);
            page.Dispose();
        }

        client.Dispose();
        // The programs of the job may still be ending, with files of the folder open.
        await WaitFor(() => Task.FromResult(TryDeleteFolder()), "the test's folder to be free");
    }

    /// <summary>AC-1, AC-6, AC-9, AC-16.</summary>
    [WindowsFact]
    public async Task TheDocumentedCommand_ShowsThePullRequests_WithFixedVariables_AndNoToken()
    {
        WriteSettings();
        StartPage();
        await WaitForThePr();

        JsonNode pr = Assert.Single(JsonNode.Parse(await client.GetStringAsync(PrWatchApp.PrsRoute))!["prs"]!.AsArray())!;
        Assert.Equal((PrTitle, "Alpha"), (pr["title"]!.GetValue<string>(), pr["project"]!.GetValue<string>()));
        Assert.Null(JsonNode.Parse(await client.GetStringAsync(PrWatchApp.StatusRoute))!["lastError"]);

        JsonObject call = Calls()[0];
        Dictionary<string, string> variables = call["env"]!.AsObject()
            .ToDictionary(item => item.Key, item => item.Value!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(
            new[] { "APPDATA", "LOCALAPPDATA", "PATH", "PATHEXT", "PYTHONUTF8", "SYSTEMROOT", "TEMP", "TMP", "USERPROFILE" },
            variables.Keys.Select(name => name.ToUpperInvariant()).Order(StringComparer.Ordinal));
        Assert.Equal((".EXE", "1"), (variables["PATHEXT"], variables["PYTHONUTF8"]));
        string[] path = variables["PATH"].Split(';');
        Assert.Equal(3, path.Length);
        Assert.True(File.Exists(Path.Combine(path[0], "git.exe")) && File.Exists(Path.Combine(path[1], "gh.exe")));
        Assert.Equal(Environment.SystemDirectory, path[2], ignoreCase: true);
        Assert.Equal(Environment.SystemDirectory, call["cwd"]!.GetValue<string>(), ignoreCase: true);

        // job.py's plain git is the installed one. The control: from inside the root it is the planted one.
        Assert.StartsWith("git version", call["git"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("git version", GitFromInsideTheRoot(), StringComparison.Ordinal);

        string token = ReadToken();
        Assert.True(token.Length > 20);
        Assert.DoesNotContain(token, File.ReadAllText(CallsFile), StringComparison.Ordinal);
        Assert.DoesNotContain(token, Output(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRWATCH_TEST_MARKER", File.ReadAllText(CallsFile), StringComparison.Ordinal);

        IPEndPoint[] listening = [.. IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Where(end => end.Port == port)];
        Assert.NotEmpty(listening);
        Assert.All(listening, end => Assert.True(IPAddress.IsLoopback(end.Address), end.ToString()));
        WindowsFilesTests.AssertPrivate(DataFolder);
    }

    /// <summary>AC-11: the page server comes first, and nothing is there yet.</summary>
    [WindowsFact]
    public async Task ThePageServer_MakesThePrivateFolderAndToken()
    {
        StartPage();
        await WaitForTheToken();

        await WaitFor(async () => await Code(PrWatchApp.PrsRoute) == HttpStatusCode.OK, "the worker");

        WindowsFilesTests.AssertPrivate(DataFolder);
    }

    /// <summary>AC-3, AC-10: the page is stopped or killed, or the worker is, while a poll runs with a child of its own;
    /// the worker, the poll and the child all end.</summary>
    [WindowsTheory]
    [InlineData("stop the page")]
    [InlineData("kill the page")]
    [InlineData("kill the worker")]
    public async Task WhatEnds_TakesTheRunningPollAndItsChildWithIt(string end)
    {
        string started = Path.Combine(Tools, "poll-started.json");
        File.WriteAllText(Path.Combine(Tools, "poll-blocks"), "");
        WriteSettings();
        StartPage();
        await WaitFor(() => Task.FromResult(File.Exists(started)), "the running poll");
        JsonNode pids = JsonNode.Parse(File.ReadAllText(started))!;
        Process[] processes = [.. new[] { "worker", "poll", "child" }.Select(name => Process.GetProcessById(pids[name]!.GetValue<int>()))];
        try
        {
            // The open handles stay with these processes, whatever gets their ids later.
            Assert.All(processes, process => Assert.False(process.SafeHandle.IsInvalid));
            Assert.All(processes, process => Assert.False(process.HasExited));
            Assert.Equal("PRWatch.Worker", processes[0].ProcessName);

            if (end == "stop the page")
            {
                // Ctrl+Break: Windows can't send Ctrl+C to one group of programs.
                Assert.True(GenerateConsoleCtrlEvent(1, (uint)page!.Id), "no console event");
                await page.WaitForExitAsync().WaitAsync(Bound);
            }
            else
            {
                (end == "kill the page" ? page! : processes[0]).Kill();
            }

            foreach (Process process in processes)
            {
                await process.WaitForExitAsync().WaitAsync(Bound);
            }
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>AC-16: the page server for other machines doesn't start.</summary>
    [WindowsFact]
    public async Task ThePageForOtherMachines_IsRefused()
    {
        StartPage("--RemoteWorkers=true");

        await page!.WaitForExitAsync().WaitAsync(Bound);

        Assert.NotEqual(0, page.ExitCode);
        await WaitFor(() => Task.FromResult(Output().Contains(
            PrWatchApp.NoRemoteWorkersOnWindowsText, StringComparison.Ordinal)), "the refusal");
    }

    // --- the stand-ins ---------------------------------------------------------------------------

    /// <summary>A <c>job.py</c> that writes down how it was started and what plain <c>git</c> is, then prints one pull
    /// request, or starts a child and blocks when <c>poll-blocks</c> is there.</summary>
    private void WriteJobPy()
    {
        JsonObject pr = WatcherRig.Pr("Alpha", 1, trusted: true);
        pr["title"] = PrTitle;
        JsonSerializerOptions plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(Path.Combine(Tools, "poll-output.json"),
            "{\"prs\":[" + pr.ToJsonString(plain) + "],\"skipped\":[]}", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(Tools, "job.py"), $$"""
            import json, os, subprocess, sys, time
            HERE = os.path.dirname(os.path.abspath(__file__))
            if os.path.exists(os.path.join(HERE, "poll-blocks")):
                child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(600)"])
                started = os.path.join(HERE, "poll-started.json")
                with open(started + ".new", "w", encoding="utf-8") as f:
                    json.dump({"worker": os.getppid(), "poll": os.getpid(), "child": child.pid}, f)
                os.replace(started + ".new", started)
                time.sleep(600)
            git = subprocess.run(["git", "--version"], capture_output=True, text=True).stdout
            line = {"argv": sys.argv, "cwd": os.getcwd(), "env": dict(os.environ), "git": git}
            with open({{JsonSerializer.Serialize(CallsFile)}}, "a", encoding="utf-8") as f:
                f.write(json.dumps(line) + "\n")
            with open(os.path.join(HERE, "poll-output.json"), encoding="utf-8") as f:
                print(f.read())
            """);
    }

    private void WriteSettings()
    {
        JsonObject settings = new() { ["enabled"] = true, ["factoryRoot"] = root, ["pythonPath"] = python };
        Assert.True(PrivateFolder.MakeOrCheck(DataFolder));
        Assert.True(PrivateFolder.Create(DataFolder, SettingsStore.FileName,
            Encoding.UTF8.GetBytes(settings.ToJsonString())));
    }

    private void StartPage(params string[] more)
    {
        ProcessStartInfo start = new(Path.GetFullPath(Path.Combine(RepoFiles.PathOf("."), WindowsCiTests.StartCommand)))
        {
            UseShellExecute = false,
            CreateNewProcessGroup = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = folder,
        };
        foreach (string argument in (string[])["--TokenFile=" + TokenFile, "--Port=" + Text(port), .. more])
        {
            start.ArgumentList.Add(argument);
        }

        // For this process only: no child of it may get it.
        start.Environment["PRWATCH_TEST_MARKER"] = "1";
        page = Process.Start(start)!;
        page.OutputDataReceived += (_, line) => Append(line.Data);
        page.ErrorDataReceived += (_, line) => Append(line.Data);
        page.BeginOutputReadLine();
        page.BeginErrorReadLine();
    }

    /// <summary>What plain <c>git</c> prints for a program that works in the root, as <c>job.py</c> would there.</summary>
    private string GitFromInsideTheRoot()
    {
        ProcessStartInfo start = new(python)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            WorkingDirectory = root,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(
            "import subprocess; print(subprocess.run(['git', '--version'], capture_output=True, text=True).stdout)");
        // It would take the working folder out of the search.
        start.Environment.Remove("NoDefaultCurrentDirectoryInExePath");
        using Process process = Process.Start(start)!;
        string text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return text;
    }

    // --- helpers ---------------------------------------------------------------------------------

    private async Task WaitForTheToken()
    {
        string token = "";
        await WaitFor(() =>
        {
            try
            {
                token = ReadToken();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Not there yet, or the page server still has it open.
            }

            return Task.FromResult(token.Length > 0);
        }, "the token file");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private async Task WaitForThePr()
    {
        await WaitForTheToken();
        await WaitFor(async () => await Code(PrWatchApp.PrsRoute) == HttpStatusCode.OK
            && (await client.GetStringAsync(PrWatchApp.PrsRoute)).Contains(WatcherRig.ShaA, StringComparison.Ordinal),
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

    private List<JsonObject> Calls()
    {
        return [.. File.ReadAllLines(CallsFile).Select(line => JsonNode.Parse(line)!.AsObject())];
    }

    private string ReadToken()
    {
        return File.ReadAllText(TokenFile).Trim();
    }

    private bool TryDeleteFolder()
    {
        try
        {
            Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return !Directory.Exists(folder);
        }
    }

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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroup);
}
