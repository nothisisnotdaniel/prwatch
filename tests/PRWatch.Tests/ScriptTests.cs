using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace PRWatch.Tests;

/// <summary>RoomKit's <c>scripts/launch-agent.sh</c> and <c>scripts/updater.sh</c> as PRWatch ships them (job 428,
/// AC-1 and AC-6): byte copies of the pinned package's files outside the <c>roomkit:app</c> block, and the real
/// updater ending <c>busy</c> while PRWatch holds the update lock. The updater runs only on macOS, in its own temp
/// <c>HOME</c>, with fake <c>launchctl</c>, <c>lsof</c> and <c>curl</c> first on its <c>PATH</c>.</summary>
[SupportedOSPlatform("macos")]
public sealed partial class ScriptTests
{
    private const string BlockBegin = "# roomkit:app-begin\n";

    private const string BlockEnd = "# roomkit:app-end\n";

    private const string PathsBegin = "# prwatch:paths-begin\n";

    private const string PathsEnd = "# prwatch:paths-end\n\n";

    private const string WorkerBegin = "    # prwatch:worker-begin\n";

    private const string WorkerEnd = "    # prwatch:worker-end\n";

    private static readonly TimeSpan ScriptTimeout = TimeSpan.FromSeconds(30);

    private static readonly string[] Block =
    [
        "APP_NAME=\"PRWatch\"",
        "LABEL=\"local.prwatch.server\"",
        "UPDATER_LABEL=\"local.prwatch.updater\"",
        "SUPPORT_FOLDER=\"PRWatch\"",
        "LOG_FOLDER=\"PRWatch\"",
        "REPO_SLUG=\"nothisisnotdaniel/prwatch\"",
        "RELEASES=\"https://github.com/nothisisnotdaniel/prwatch/releases\"",
        "APP_PORT=8101",
        "TARBALL_PREFIX=\"prwatch\"",
        "SERVER_NAME=\"PRWatch\"",
        "SOLUTION_FILE=\"PRWatch.slnx\"",
    ];

    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const UnixFileMode Executable = Private | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    // --- AC-1: byte copies outside the app block -----------------------------------------------

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("launch-agent.sh")]
    [InlineData("updater.sh")]
    public void Script_IsThePinnedPackagesCopy_OutsideTheAppBlock_WithPRWatchsValues(string name)
    {
        byte[] ours = File.ReadAllBytes(RepoFiles.PathOf("scripts/" + name));
        string package = Path.Combine(PackageFolder(), "scripts", name);
        byte[] theirs = File.ReadAllBytes(package);

        // The check of the worker's signature is a block in both (docs/signing.md). PRWatch's own command is one more,
        // which only launch-agent.sh has (docs/settings-paths.md).
        byte[] roomKits = Cut(ours, WorkerBegin, WorkerEnd).Outside;
        roomKits = name == "launch-agent.sh" ? Cut(roomKits, PathsBegin, PathsEnd).Outside : roomKits;
        (byte[] ourRest, string ourBlock) = Cut(roomKits);
        (byte[] theirRest, _) = Cut(theirs);
        Assert.Equal(theirRest, ourRest);
        Assert.Equal(Block, ourBlock.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Executable, File.GetUnixFileMode(RepoFiles.PathOf("scripts/" + name)));
        }
    }

    // --- job 1103, AC-9: the worker's signature -------------------------------------------------

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void WorkerBlock_IsTheSameInBothScripts_AtTheEndOfVerifySignature()
    {
        List<string> blocks = [];
        foreach (string name in new[] { "launch-agent.sh", "updater.sh" })
        {
            byte[] file = File.ReadAllBytes(RepoFiles.PathOf("scripts/" + name));
            string text = Encoding.Latin1.GetString(file);
            string function = text[text.IndexOf("\nverify_signature() {\n", StringComparison.Ordinal)..];
            function = function[..(function.IndexOf("\n}\n", StringComparison.Ordinal) + 1)];
            Assert.EndsWith(WorkerEnd, function, StringComparison.Ordinal);
            Assert.Contains("    done\n" + WorkerBegin, function, StringComparison.Ordinal);
            blocks.Add(Cut(file, WorkerBegin, WorkerEnd).Inside);
        }

        Assert.Equal(blocks[0], blocks[1]);
    }

    // --- job 1083, AC-3 and AC-15: launch-agent.sh paths ------------------------------------------

    /// <summary>Each option reaches the installed worker as one argument, and its exit code comes back; per install
    /// kind.</summary>
    [MacTheory(SkipReasons.MacScripts)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Paths_HandsEachOptionOn_ToTheInstalledWorker(bool release)
    {
        string folder = NewFolder();
        try
        {
            Install install = Arrange(folder, withSettings: false);
            string worker = Path.Combine(install.Support, "server", "PRWatch.Worker");
            string log = Path.Combine(folder, "arguments");
            string standIn = "#!/bin/sh\nfor a in \"$@\"; do printf '%s|' \"$a\"; done > '" + log + "'\nexit 7\n";
            if (release)
            {
                WriteTool(worker, standIn);
            }
            else
            {
                File.Delete(Path.Combine(install.Support, "installed-release"));
                File.WriteAllText(worker + ".dll", "");
                WriteTool(Path.Combine(install.Bin, "dotnet"), standIn);
            }

            (int code, _, string error) = await RunLaunchAgent(install, "paths", "--claude-root",
                "/a b/$HOME/\"q\"/it's/$(touch x)`id`;*", "--claude-program=none");

            Assert.Equal("", error);
            Assert.Equal(7, code);
            Assert.Equal(
                (release ? "" : worker + ".dll|")
                + "paths|--claude-root|/a b/$HOME/\"q\"/it's/$(touch x)`id`;*|--claude-program=none|",
                File.ReadAllText(log));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Job 1113: the words of <c>devices</c> reach the worker the same way, also none.</summary>
    [MacTheory(SkipReasons.MacScripts)]
    [InlineData]
    [InlineData("confirm")]
    [InlineData("remove", "a b$(touch x);*")]
    [InlineData("address", "https://mac.example.ts.net:8443")]
    public async Task Devices_HandsItsWordsOn_ToTheInstalledWorker(params string[] words)
    {
        string folder = NewFolder();
        try
        {
            Install install = Arrange(folder, withSettings: false);
            string log = Path.Combine(folder, "arguments");
            WriteTool(Path.Combine(install.Support, "server", "PRWatch.Worker"),
                "#!/bin/sh\nfor a in \"$@\"; do printf '%s|' \"$a\"; done > '" + log + "'\nexit 7\n");

            (int code, _, string error) = await RunLaunchAgent(install, ["devices", .. words]);

            Assert.Equal(("", 7), (error, code));
            Assert.Equal("devices|" + string.Concat(words.Select(word => word + "|")), File.ReadAllText(log));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [MacTheory(SkipReasons.MacScripts)]
    [InlineData("nothing installed")]
    [InlineData("older release")]
    [InlineData("linked worker folder")]
    [InlineData("linked support folder")]
    [InlineData("no options")]
    public async Task Paths_WithoutAUsableInstall_StartsNothing(string how)
    {
        string folder = NewFolder();
        try
        {
            Install install = Arrange(folder, withSettings: false);
            string server = Path.Combine(install.Support, "server");
            string log = Path.Combine(folder, "started");
            WriteTool(Path.Combine(install.Bin, "dotnet"), "#!/bin/sh\ntouch '" + log + "'\n");
            if (how != "older release")
            {
                WriteTool(Path.Combine(server, "PRWatch.Worker"), "#!/bin/sh\ntouch '" + log + "'\n");
            }

            string text = "isn't installed";
            switch (how)
            {
                case "nothing installed":
                    Directory.Delete(install.Support, recursive: true);
                    break;
                case "linked worker folder":
                    Directory.Move(server, Path.Combine(folder, "moved"));
                    Directory.CreateSymbolicLink(server, Path.Combine(folder, "moved"));
                    text = "symlink";
                    break;
                case "linked support folder":
                    Directory.Move(install.Support, Path.Combine(folder, "moved"));
                    Directory.CreateSymbolicLink(install.Support, Path.Combine(folder, "moved"));
                    text = "symlink";
                    break;
                case "no options":
                    text = "launch-agent.sh paths [--claude-root";
                    break;
            }

            string[] arguments = how == "no options" ? ["paths"] : ["paths", "--claude-root", "none"];
            (int code, string output, string error) = await RunLaunchAgent(install, arguments);

            Assert.NotEqual(0, code);
            Assert.Contains(text, output + error, StringComparison.Ordinal);
            Assert.False(File.Exists(log));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The other commands don't enter the block: it is one <c>if</c> on the words <c>paths</c> and
    /// <c>devices</c>, after a longer usage text, right before RoomKit's own choice of the command; and it has no
    /// <c>eval</c>.</summary>
    [NotWindowsFact(SkipReasons.MacScripts)]
    public void PathsBlock_IsOnlyForItsOwnCommand()
    {
        string text = Encoding.Latin1.GetString(File.ReadAllBytes(RepoFiles.PathOf("scripts/launch-agent.sh")));
        string block = Cut(Encoding.Latin1.GetBytes(text), PathsBegin, PathsEnd).Inside;

        Assert.Contains(PathsEnd + "case ${1:-} in\n", text, StringComparison.Ordinal);
        Assert.Equal(text.IndexOf("\ncase ${1:-} in\n", StringComparison.Ordinal) + 1,
            text.IndexOf(PathsEnd, StringComparison.Ordinal) + PathsEnd.Length);
        Assert.DoesNotContain("eval", block, StringComparison.Ordinal);
        string[] outer = [.. block.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line[0] is not (' ' or '#'))];
        Assert.Equal(
            ["USAGE=\"$USAGE", "if [ \"${1:-}\" = paths ] || [ \"${1:-}\" = devices ]; then", "fi"], outer);
    }

    /// <summary>Runs <c>/bin/sh launch-agent.sh</c> with only <c>HOME</c> and <c>PATH</c> set, both the test's
    /// own.</summary>
    private static async Task<(int ExitCode, string Output, string Error)> RunLaunchAgent(Install install,
        params string[] arguments)
    {
        ProcessStartInfo start = new("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = install.Root,
        };
        start.ArgumentList.Add(RepoFiles.PathOf("scripts/launch-agent.sh"));
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Clear();
        start.Environment["HOME"] = install.Home;
        start.Environment["PATH"] = install.Bin + ":/usr/bin:/bin";
        using Process process = Process.Start(start)!;
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        using CancellationTokenSource timeout = new(ScriptTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("launch-agent.sh did not exit within " + ScriptTimeout.TotalSeconds + " s");
        }

        return (process.ExitCode, await output, await error);
    }

    // --- AC-6: the real updater while PRWatch holds the lock -----------------------------------

    [MacFact(SkipReasons.MacScripts)]
    public async Task Updater_WhilePRWatchHoldsTheLock_EndsBusy_WithoutANetworkCall()
    {
        string folder = NewFolder();
        try
        {
            Install install = Arrange(folder, withSettings: true);
            UpdateLock updateLock = new(install.Support);
            Assert.True(updateLock.TryAcquire());

            string last = await RunUpdater(install);

            Assert.EndsWith(" busy v0.1.0", last, StringComparison.Ordinal);
            Assert.False(File.Exists(install.CurlCalls));
            Assert.Equal(LockHolder.Run, updateLock.Holder());
            Assert.True(updateLock.Release());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [MacFact(SkipReasons.MacScripts)]
    public async Task Updater_WithoutTheSettingsFile_EndsOff()
    {
        string folder = NewFolder();
        try
        {
            Install install = Arrange(folder, withSettings: false);
            UpdateLock updateLock = new(install.Support);
            Assert.True(updateLock.TryAcquire());

            string last = await RunUpdater(install);

            Assert.EndsWith(" off", last, StringComparison.Ordinal);
            Assert.False(File.Exists(install.CurlCalls));
            Assert.Equal(LockHolder.Run, updateLock.Holder());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- job 856, AC-2: the settings.json form RoomKit 0.1.0 writes for the Updates block --------

    /// <summary>RoomKit 0.1.0's <c>UpdateSettingsStore</c> writes
    /// <c>{"autoUpdate":B,"channel":"C","updateInterval":N}</c> and one line break (0600); no test may post to
    /// its route, so the form is a literal. The real updater accepts it: on, it gets as far as the lock (busy, no
    /// curl call).</summary>
    [MacTheory(SkipReasons.MacScripts)]
    [InlineData("stable", 30)]
    [InlineData("stable", 60)]
    [InlineData("stable", 120)]
    [InlineData("stable", 360)]
    [InlineData("stable", 720)]
    [InlineData("develop", 30)]
    [InlineData("develop", 60)]
    [InlineData("develop", 120)]
    [InlineData("develop", 360)]
    [InlineData("develop", 720)]
    public async Task Updater_AcceptsRoomKitsWrittenSettings_AndEndsBusy(string channel, int interval)
    {
        string folder = NewFolder();
        try
        {
            Install install = Arrange(folder, RoomKitSettings(true, channel, interval));
            UpdateLock updateLock = new(install.Support);
            Assert.True(updateLock.TryAcquire());

            string last = await RunUpdater(install);

            Assert.EndsWith(" busy v0.1.0", last, StringComparison.Ordinal);
            Assert.False(File.Exists(install.CurlCalls));
            Assert.Equal(LockHolder.Run, updateLock.Holder());
            Assert.True(updateLock.Release());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [MacFact(SkipReasons.MacScripts)]
    public async Task Updater_WithRoomKitsWrittenSettingsSwitchedOff_EndsOff()
    {
        string folder = NewFolder();
        try
        {
            Install install = Arrange(folder, RoomKitSettings(false, "develop", 120));
            UpdateLock updateLock = new(install.Support);
            Assert.True(updateLock.TryAcquire());

            string last = await RunUpdater(install);

            Assert.EndsWith(" off", last, StringComparison.Ordinal);
            Assert.False(File.Exists(install.CurlCalls));
            Assert.True(updateLock.Release());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string RoomKitSettings(bool autoUpdate, string channel, int interval)
    {
        return "{\"autoUpdate\":" + (autoUpdate ? "true" : "false") + ",\"channel\":\"" + channel
            + "\",\"updateInterval\":" + interval.ToString(CultureInfo.InvariantCulture) + "}\n";
    }

    // --- helpers ---------------------------------------------------------------------------------

    /// <summary>The pinned RoomKit package: <c>&lt;NuGet packages&gt;/roomkit/&lt;version&gt;</c>, the version read
    /// from <c>src/PRWatch/PRWatch.csproj</c>.</summary>
    private static string PackageFolder()
    {
        Match pinned = PinPattern().Match(RepoFiles.Read("src/PRWatch/PRWatch.csproj"));
        Assert.True(pinned.Success, "RoomKit version pin not found");
        string packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } set
            ? set
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        return Path.Combine(packages, "roomkit", pinned.Groups["v"].Value);
    }

    /// <summary>The file without its one app block (begin and end lines included), and the lines between.</summary>
    private static (byte[] Outside, string Inside) Cut(byte[] file)
    {
        return Cut(file, BlockBegin, BlockEnd);
    }

    private static (byte[] Outside, string Inside) Cut(byte[] file, string beginLine, string endLine)
    {
        string text = Encoding.Latin1.GetString(file);
        int begin = text.IndexOf(beginLine, StringComparison.Ordinal);
        Assert.True(begin >= 0, "no begin line");
        Assert.Equal(begin, text.LastIndexOf(beginLine, StringComparison.Ordinal));
        int end = text.IndexOf(endLine, begin, StringComparison.Ordinal);
        Assert.True(end > begin, "no end line");
        Assert.Equal(end, text.LastIndexOf(endLine, StringComparison.Ordinal));
        string rest = text[..begin] + text[(end + endLine.Length)..];
        return (Encoding.Latin1.GetBytes(rest), text[(begin + beginLine.Length)..end]);
    }

    private static string NewFolder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-script-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>A release install in <c>&lt;folder&gt;/home</c>: the private support folder with
    /// <c>installed-release</c> <c>v0.1.0</c>, <c>server/</c> and (when asked) <c>settings.json</c>
    /// <c>{"autoUpdate":true}</c>, the server plist, an empty <c>factory/jobs/</c> in <c>&lt;folder&gt;/root</c> and
    /// a fake bin with <c>launchctl</c> and <c>lsof</c> (exit 1, print nothing) and <c>curl</c> (logs a call,
    /// exit 1).</summary>
    [SupportedOSPlatform("macos")]
    private static Install Arrange(string folder, bool withSettings)
    {
        return Arrange(folder, withSettings ? "{\"autoUpdate\":true}" : null);
    }

    /// <summary>As <see cref="Arrange(string, bool)"/>, with <paramref name="settings"/> (when not null) as the
    /// exact text of <c>settings.json</c> (0600).</summary>
    [SupportedOSPlatform("macos")]
    private static Install Arrange(string folder, string? settings)
    {
        string home = Path.Combine(folder, "home");
        string support = Path.Combine(home, "Library", "Application Support", "PRWatch");
        Directory.CreateDirectory(support);
        File.SetUnixFileMode(support, Private);
        if (settings is not null)
        {
            WritePrivate(Path.Combine(support, "settings.json"), settings);
        }

        WritePrivate(Path.Combine(support, "installed-release"), "v0.1.0\n");
        Directory.CreateDirectory(Path.Combine(support, "server"));
        string agents = Path.Combine(home, "Library", "LaunchAgents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "local.prwatch.server.plist"), "<plist/>\n");
        string root = Path.Combine(folder, "root");
        Directory.CreateDirectory(Path.Combine(root, "factory", "jobs"));

        string bin = Path.Combine(folder, "fake-bin");
        Directory.CreateDirectory(bin);
        string curlCalls = Path.Combine(folder, "curl-calls");
        WriteTool(Path.Combine(bin, "launchctl"), "#!/bin/sh\nexit 1\n");
        WriteTool(Path.Combine(bin, "lsof"), "#!/bin/sh\nexit 1\n");
        WriteTool(Path.Combine(bin, "curl"), "#!/bin/sh\necho called >> '" + curlCalls + "'\nexit 1\n");
        return new Install(home, support, root, bin, curlCalls);
    }

    [SupportedOSPlatform("macos")]
    private static void WritePrivate(string path, string text)
    {
        File.WriteAllText(path, text, new UTF8Encoding(false));
        File.SetUnixFileMode(path, PrivateFile);
    }

    [SupportedOSPlatform("macos")]
    private static void WriteTool(string path, string text)
    {
        File.WriteAllText(path, text, new UTF8Encoding(false));
        File.SetUnixFileMode(path, Private);
    }

    /// <summary>Runs <c>/bin/sh updater.sh --factory-root &lt;root&gt;</c> with only <c>HOME</c> and
    /// <c>PATH</c> set, waits for its exit within <see cref="ScriptTimeout"/> and returns the last stdout
    /// line.</summary>
    private static async Task<string> RunUpdater(Install install)
    {
        ProcessStartInfo start = new("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = install.Root,
        };
        start.ArgumentList.Add(RepoFiles.PathOf("scripts/updater.sh"));
        start.ArgumentList.Add("--factory-root");
        start.ArgumentList.Add(install.Root);
        start.Environment.Clear();
        start.Environment["HOME"] = install.Home;
        start.Environment["PATH"] = install.Bin + ":/usr/bin:/bin";
        using Process process = Process.Start(start)!;
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        using CancellationTokenSource timeout = new(ScriptTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("updater.sh did not exit within " + ScriptTimeout.TotalSeconds + " s");
        }

        string text = await output;
        await error;
        Assert.Equal(0, process.ExitCode);
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(lines);
        return lines[^1];
    }

    [GeneratedRegex("Include=\"RoomKit\" Version=\"\\[(?<v>[0-9A-Za-z.-]+)\\]\"", RegexOptions.CultureInvariant)]
    private static partial Regex PinPattern();

    private sealed record Install(string Home, string Support, string Root, string Bin, string CurlCalls);
}
