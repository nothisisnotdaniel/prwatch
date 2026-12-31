using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>What the worker and the page server do on Windows, with <see cref="HostSystem.Windows"/> injected: which
/// programs a poll runs with, and that nothing is reviewed, tapped or paired. The programs of a poll are scripts in the
/// test's own folder, so the tests that poll run on the Mac; <see cref="WindowsTwoProgramsTests"/> polls on Windows
/// itself.</summary>
public sealed class WindowsHostTests
{
    private const string Secret = "secret-token";

    // --- the poll ------------------------------------------------------------------------------------

    /// <summary>AC-2: with a program missing nothing runs, and the status names that program.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("python.exe", StatusError.PythonMissing)]
    [InlineData("git.exe", StatusError.GitMissing)]
    [InlineData("gh.exe", StatusError.GhMissing)]
    public async Task AMissingProgram_StopsThePoll_AndIsNamed(string missing, string code)
    {
        using WatcherRig rig = new(windows: Programs);
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        Directory.EnumerateFiles(rig.Folder, missing, SearchOption.AllDirectories).ToList().ForEach(File.Delete);

        await rig.Poll();

        Assert.Equal(code, rig.Status.Current.LastError?.Code);
        Assert.Empty(rig.Calls());
        Assert.Empty(rig.Status.Current.Prs);
    }

    /// <summary>AC-6: a git that is set in the factory root counts as missing, and nothing is started.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task AProgramInTheRoot_StopsThePoll()
    {
        using WatcherRig rig = new(windows: rig => Programs(rig, Path.Combine(rig.Root, "tools", "git.exe")));
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        Directory.CreateDirectory(Path.Combine(rig.Root, "tools"));
        File.WriteAllText(Path.Combine(rig.Root, "tools", "git.exe"), "never run");

        await rig.Poll();

        Assert.Equal(StatusError.GitMissing, rig.Status.Current.LastError?.Code);
        Assert.Empty(rig.Calls());
    }

    /// <summary>AC-8, AC-9: the poll's variables are the fixed list alone, its <c>PATH</c> is the folders of git and gh and
    /// the system folder, and it works outside the root.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task ThePoll_HasTheFixedVariables_AndWorksOutsideTheRoot()
    {
        using WatcherRig rig = new(windows: Programs, readVariable: name => ChildEnvironment.WindowsVariables
            .Contains(name, StringComparer.Ordinal) ? "value of " + name : Secret);
        rig.Output([WatcherRig.Pr("Alpha", 1)]);

        await rig.Poll();

        Assert.Null(rig.Status.Current.LastError);
        JsonElement call = Assert.Single(rig.Calls());
        Assert.DoesNotContain(Secret, call.GetRawText(), StringComparison.Ordinal);
        Assert.False(call.GetProperty("cwdIsRoot").GetBoolean());
        Assert.EndsWith("/system", call.GetProperty("cwd").GetString(), StringComparison.Ordinal);
        Dictionary<string, string> variables = call.GetProperty("env").EnumerateObject()
            .ToDictionary(item => item.Name, item => item.Value.GetString()!, StringComparer.Ordinal);
        // The shell that stands in for python.exe, and the Mac's python, add these themselves.
        foreach (string own in new[]
        {
            "PWD", "SHLVL", "_", "OLDPWD", "LC_CTYPE", "__CF_USER_TEXT_ENCODING", "SDKROOT", "CPATH", "LIBRARY_PATH",
            "MANPATH",
        })
        {
            variables.Remove(own);
        }

        Assert.Equal(
            new[] { "APPDATA", "LOCALAPPDATA", "PATH", "PATHEXT", "PYTHONUTF8", "SystemRoot", "TEMP", "TMP", "USERPROFILE" },
            variables.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((".EXE", "1"), (variables["PATHEXT"], variables["PYTHONUTF8"]));
        Assert.Equal(
            string.Join(';', Path.Combine(rig.Folder, "programs", "Git", "cmd"),
                Path.Combine(rig.Folder, "programs", "GitHub CLI"), Path.Combine(rig.Folder, "system")),
            variables["PATH"]);
    }

    /// <summary>AC-13: a trusted author's pull request that is due on the Mac is listed, and no check, tag or review
    /// starts, also with a request file already in its place.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADuePullRequest_IsListed_AndNeverReviewed(bool requested)
    {
        using WatcherRig mac = new();
        using WatcherRig windows = new(windows: Programs);
        foreach (WatcherRig rig in new[] { mac, windows })
        {
            rig.Change("{\"roots\":{\"claude\":{\"autoReviewTrusted\":true}}}");
            rig.Output([WatcherRig.Pr("Alpha", 1, request: requested ? "review" : null)]);
            if (requested)
            {
                string prs = Path.Combine(rig.Root, "factory", "prs", "Alpha-1");
                Directory.CreateDirectory(prs);
                File.WriteAllText(Path.Combine(prs, RequestWriter.FileName), JsonSerializer.Serialize(new
                {
                    action = "review", headSha = WatcherRig.ShaA, consent = false,
                    at = rig.Clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                }));
            }

            await rig.Poll();
            Assert.Null(rig.Status.Current.LastError);
            Assert.Single(rig.Status.Current.Prs);
        }

        Assert.NotEmpty(mac.Runner.Calls);
        Assert.Empty(windows.Runner.Calls);
        Assert.Empty(windows.Check.Calls);
        Assert.Empty(windows.Tag.Calls);
        Assert.Empty(windows.Status.Current.Runs);
    }

    /// <summary>AC-14: a Game Factory root in the settings is never polled.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task AGameRootInTheSettings_StartsNothing()
    {
        using WatcherRig rig = new(windows: Programs);
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.AddGame();

        await rig.Poll();

        Assert.Single(rig.Calls());
        Assert.Empty(rig.GameCalls());
        Assert.Equal("Alpha", Assert.Single(rig.Status.Current.Prs).Project);
    }

    /// <summary>AC-15: watching without a Claude program polls.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task WithoutAClaudeProgram_ItWatches()
    {
        using WatcherRig rig = new(windows: Programs, open: false);
        rig.Open();
        rig.Change("{\"enabled\":true}");
        rig.Output([WatcherRig.Pr("Alpha", 1)]);

        await rig.Poll();

        Assert.Null(rig.Settings.Current.ClaudePath);
        Assert.Null(rig.Status.Current.LastError);
        Assert.Single(rig.Status.Current.Prs);
    }

    // --- the page server -----------------------------------------------------------------------------

    /// <summary>AC-13: the worker refuses every tap itself, whatever a page sends, and writes no request.</summary>
    [Theory]
    [InlineData(PrWatchApp.ReviewRoute)]
    [InlineData(PrWatchApp.MergeRoute)]
    [InlineData(PrWatchApp.CancelRoute)]
    public async Task ATap_IsRefusedByTheWorker_AndWritesNothing(string route)
    {
        using PrWatchFactory factory = NewHost();
        using HttpClient client = factory.CreateTokenClient();

        (HttpStatusCode code, string answer) = await Post(client, route,
            "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":\"" + WatcherRig.ShaA
            + "\",\"consent\":false}");

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"not_on_windows\"}"), (code, answer));
        Assert.False(Directory.Exists(Path.Combine(factory.FactoryRoot!, "factory", "prs")));
    }

    /// <summary>AC-7: a page change that names a program's path is refused, and saves nothing.</summary>
    [Theory]
    [InlineData("pythonPath")]
    [InlineData("gitPath")]
    [InlineData("ghPath")]
    public async Task APageChange_OfAProgram_Is409_AndSavesNothing(string field)
    {
        using PrWatchFactory factory = NewHost();
        using HttpClient client = factory.CreateTokenClient();

        (HttpStatusCode code, string answer) = await Post(client, PrWatchApp.SettingsRoute,
            "{\"pollMinutes\":9,\"" + field + "\":\"C:\\\\evil\\\\git.exe\"}");

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"paths_only_on_machine\"}"), (code, answer));
        Assert.False(File.Exists(Path.Combine(factory.DataFolder, SettingsStore.FileName)));
    }

    /// <summary>Job 1129, AC-14: a body with a <c>faceId</c> is an unknown field there, as before.</summary>
    [Fact]
    public async Task ASignedBody_IsNoSettingsChange_AndAPlainOneIsSaved()
    {
        using PrWatchFactory factory = NewHost();
        using HttpClient client = factory.CreateTokenClient();

        (HttpStatusCode code, string answer) = await Post(client, PrWatchApp.SettingsRoute,
            "{\"change\":\"{}\",\"faceId\":{}}");

        Assert.Equal(HttpStatusCode.BadRequest, code);
        Assert.Contains(SettingsRules.UnknownKey, answer, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(factory.DataFolder, SettingsStore.FileName)));
        Assert.Equal(HttpStatusCode.OK, (await Post(client, PrWatchApp.SettingsRoute, "{\"pollMinutes\":9}")).Item1);
    }

    /// <summary>AC-13, AC-16: the page is told that it runs on Windows, without workers on other machines, and that no
    /// review works; the Mac's answers have neither field.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheAnswers_SayWindows_OnlyThere(bool windows)
    {
        using PrWatchFactory factory = NewHost(windows ? HostSystem.Windows : HostSystem.Mac);
        using HttpClient client = factory.CreateTokenClient();

        Assert.Equal("{\"remote\":false," + (windows ? "\"windows\":true," : "")
                + "\"olderWorkerAt\":null,\"olderPageAt\":null}",
            await client.GetStringAsync("/api/connection"));
        Assert.Equal(windows
                ? "{\"prs\":[],\"faceId\":false,\"settingsFaceId\":false,"
                    + "\"reviewsUnavailable\":true,\"gameUnavailable\":false}"
                : "{\"prs\":[],\"faceId\":false,\"settingsFaceId\":false}",
            await client.GetStringAsync(PrWatchApp.PrsRoute));
    }

    /// <summary>AC-9: the worker is started as an <c>.exe</c> with the fixed variables, and the system folder is its whole
    /// <c>PATH</c>.</summary>
    [Fact]
    public void TheWorker_GetsTheFixedVariables()
    {
        IConfiguration configuration = new ConfigurationBuilder().Build();

        System.Diagnostics.ProcessStartInfo start = WorkerProcess.StartInfo(Path.Combine("server", "PRWatch.exe"),
            "server", configuration, DevOptions.None,
            name => ChildEnvironment.WindowsVariables.Contains(name, StringComparer.Ordinal) ? "v" : Secret,
            HostSystem.Windows);

        Assert.Equal(Path.Combine("server", "PRWatch.Worker.exe"), start.FileName);
        Assert.Equal(
            ["APPDATA", "LOCALAPPDATA", "PATH", "SystemRoot", "TEMP", "TMP", "USERPROFILE"],
            start.Environment.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(Environment.SystemDirectory, start.Environment["PATH"]);
        Assert.DoesNotContain(Secret, start.Environment.Values);
    }

    // --- the worker program --------------------------------------------------------------------------

    /// <summary>AC-10: a worker that can't make sure that its programs end with it stops before it reads its files,
    /// connects or starts anything.</summary>
    [Fact]
    public async Task AWorkerThatCantProtectItself_StopsBeforeAnything()
    {
        string folder = Directory.CreateTempSubdirectory("prwatch-protect-").FullName;
        try
        {
            string data = Path.Combine(folder, "PRWatch");
            int asked = 0;

            int code = await WorkerApp.RunAsync(["--TokenFile=" + Path.Combine(data, "access-token")], () =>
            {
                asked++;
                return false;
            }).WaitAsync(WatcherRig.Bound);

            Assert.Equal((1, 1), (code, asked));
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>AC-16: an address and a key copied from a Mac don't lead the worker to another machine.</summary>
    [Fact]
    public void OnWindows_TheWorkerLooksForNoOtherMachine()
    {
        Assert.Null(WorkerApp.PageFiles("data", HostSystem.Windows));
        Assert.NotNull(WorkerApp.PageFiles("data", HostSystem.Mac));
    }

    /// <summary>AC-16: each command for a page server on another machine is refused and writes nothing.</summary>
    [Theory]
    [InlineData("connect", "https://mini.example.ts.net")]
    [InlineData("confirm", null)]
    [InlineData("disconnect", null)]
    public async Task ACommandForAnotherMachine_IsRefused(string command, string? address)
    {
        string folder = Directory.CreateTempSubdirectory("prwatch-connect-").FullName;
        try
        {
            using StringReader input = new("y\n");
            using StringWriter output = new();
            string[] args = address is null ? [command] : [command, address];

            int code = await new RemoteCommands(input, output, HostSystem.Windows).RunAsync(
                [.. args, "--TokenFile", Path.Combine(folder, "PRWatch", "access-token")], "PC", CancellationToken.None);

            Assert.Equal((1, RemoteCommands.NotOnWindowsText), (code, output.ToString().TrimEnd()));
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- helpers -------------------------------------------------------------------------------------

    private static PrWatchFactory NewHost(HostSystem? system = null)
    {
        PrWatchFactory factory = new() { System = system ?? HostSystem.Windows };
        factory.FactoryRoot = TestFactoryRoot.Create(factory.TempFolder);
        return factory;
    }

    private static async Task<(HttpStatusCode Code, string Answer)> Post(HttpClient client, string route, string body)
    {
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(route, content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>The programs of a poll in the rig's folder: <c>python.exe</c> is a script that runs the real python, git
    /// and gh are never run.</summary>
    private static WindowsPrograms Programs(WatcherRig rig)
    {
        return Programs(rig, git: null);
    }

    /// <summary>The same with the path <paramref name="git"/> set.</summary>
    private static WindowsPrograms Programs(WatcherRig rig, string? git)
    {
        WindowsFolders folders = new()
        {
            ProgramFiles = Path.Combine(rig.Folder, "programs"),
            LocalAppData = Path.Combine(rig.Folder, "local"),
            System = Path.Combine(rig.Folder, "system"),
        };
        string python = TestPrograms.Find("python3", PollRunner.FixedPath)
            ?? throw new InvalidOperationException("python3 was not found.");
        Directory.CreateDirectory(folders.System);
        foreach ((string place, string name, string line) in new[]
        {
            (Path.Combine(folders.LocalAppData, "Programs", "Python", "Python314"), "python.exe",
                "exec '" + python + "' \"$@\""),
            (Path.Combine(folders.ProgramFiles, "Git", "cmd"), "git.exe", "exit 99"),
            (Path.Combine(folders.ProgramFiles, "GitHub CLI"), "gh.exe", "exit 99"),
        })
        {
            Directory.CreateDirectory(place);
            string file = Path.Combine(place, name);
            File.WriteAllText(file, "#!/bin/sh\n" + line + "\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        return new WindowsPrograms(folders, () => rig.Settings.Current with { GitPath = git }, toolPath: null);
    }
}
