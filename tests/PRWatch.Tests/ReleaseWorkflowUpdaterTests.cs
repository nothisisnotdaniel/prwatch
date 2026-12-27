using System.Security.Cryptography;

namespace PRWatch.Tests;

/// <summary>An installed PRWatch of one program updates to a release of two (job 1055, AC-5): the real
/// <c>scripts/updater.sh</c> in a temp <c>HOME</c>, with a stand-in <c>launchctl</c>, <c>curl</c>, <c>lsof</c> and
/// <c>sleep</c> first on its <c>PATH</c>, so nothing of this Mac's own install, launchd or the network is
/// touched. It runs on macOS only, as the updater does.</summary>
public sealed partial class ReleaseWorkflowTests
{
    private const string OldVersion = "0.1.0";

    private const string NewVersion = "0.2.0";

    /// <summary>The pid that the stand-in <c>launchctl</c> and <c>lsof</c> both report.</summary>
    private const string ServerPid = "4242";

    private static readonly TimeSpan UpdaterLimit = TimeSpan.FromSeconds(60);

    private string Home => Path.Combine(folder, "home");

    private string Support => Path.Combine(Home, "Library", "Application Support", "PRWatch");

    private string ServerPlist => Path.Combine(Home, "Library", "LaunchAgents", "local.prwatch.server.plist");

    [Fact]
    public void Updater_BringsTheWorkerToAnInstallOfOneProgram()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        ArrangeUpdate(healthy: true);
        string plist = File.ReadAllText(ServerPlist);

        string log = RunUpdater();

        Assert.EndsWith(" updated v" + OldVersion + " v" + NewVersion + "\n", log, StringComparison.Ordinal);
        Assert.Contains("\"result\":\"updated\"", ReadResult(), StringComparison.Ordinal);
        Assert.Equal(["PRWatch", "PRWatch.Worker", "wwwroot/index.html"], FilesIn(Path.Combine(Support, "server")));
        foreach (string program in new[] { "PRWatch", "PRWatch.Worker" })
        {
            string file = Path.Combine(Support, "server", program);
            Assert.Equal(ProgramText(program, NewVersion), File.ReadAllText(file));
            Assert.True(OperatingSystem.IsWindows() || File.GetUnixFileMode(file).HasFlag(UnixFileMode.UserExecute));
        }

        Assert.Equal(plist, File.ReadAllText(ServerPlist));
        Assert.Equal("v" + NewVersion + "\n", File.ReadAllText(Path.Combine(Support, "installed-release")));
    }

    [Fact]
    public void Updater_AfterAFailedHealthCheck_PutsTheOldFolderBackWhole()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        ArrangeUpdate(healthy: false);
        string plist = File.ReadAllText(ServerPlist);

        string log = RunUpdater();

        Assert.EndsWith(" rolled_back v" + OldVersion + " v" + NewVersion + "\n", log, StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"no_answer\"", ReadResult(), StringComparison.Ordinal);
        string server = Path.Combine(Support, "server");
        Assert.Equal(["PRWatch", "wwwroot/index.html"], FilesIn(server));
        Assert.Equal(ProgramText("PRWatch", OldVersion), File.ReadAllText(Path.Combine(server, "PRWatch")));
        Assert.False(Path.Exists(Path.Combine(Support, "server.previous")));
        Assert.Equal(plist, File.ReadAllText(ServerPlist));
        Assert.Equal("v" + OldVersion + "\n", File.ReadAllText(Path.Combine(Support, "installed-release")));
    }

    /// <summary>An install of the old version with <c>PRWatch</c> alone, the new release with both programs and the
    /// stand-ins. With <paramref name="healthy"/> <c>false</c> the new version never answers <c>/health</c>.</summary>
    private void ArrangeUpdate(bool healthy)
    {
        Directory.CreateDirectory(Path.Combine(folder, "root", "factory", "jobs"));
        Directory.CreateDirectory(Path.GetDirectoryName(ServerPlist)!);
        File.WriteAllText(ServerPlist, "<plist>of the install</plist>\n");
        CreatePrivateFolder(Support);
        WritePrivate("settings.json", "{\"autoUpdate\":true}\n");
        WritePrivate("installed-release", "v" + OldVersion + "\n");
        WriteProgramFolder(Path.Combine(Support, "server"), OldVersion, "PRWatch");

        string name = "prwatch-" + NewVersion + "-osx-arm64";
        string release = Path.Combine(folder, "release");
        WriteProgramFolder(Path.Combine(release, name), NewVersion, "PRWatch", "PRWatch.Worker");
        string tarball = name + ".tar.gz";
        (int code, _, string error) = Run(["/usr/bin/tar", "-czf", tarball, name], "", [], release);
        Assert.True(code == 0, error);
        string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(release, tarball))));
        File.WriteAllText(Path.Combine(release, "SHA256SUMS"), hash + "  " + tarball + "\n");

        WriteStandIns(release, healthy);
    }

    private void WriteStandIns(string release, bool healthy)
    {
        string bin = Path.Combine(folder, "stand-ins");
        Directory.CreateDirectory(bin);
        // The service is loaded while the file "booted-out" is missing.
        string bootedOut = Path.Combine(folder, "booted-out");
        WriteExecutable(Path.Combine(bin, "launchctl"), $$"""
            #!/bin/sh
            case $1 in
                print)
                    [ ! -e '{{bootedOut}}' ] || exit 113
                    printf '\tstate = running\n\tpid = {{ServerPid}}\n' ;;
                bootout) : >'{{bootedOut}}' ;;
                bootstrap)
                    [ "$3" = '{{ServerPlist}}' ] || exit 5
                    rm -f '{{bootedOut}}' ;;
                *) exit 64 ;;
            esac

            """.ReplaceLineEndings("\n"));
        WriteExecutable(Path.Combine(bin, "lsof"), "#!/bin/sh\necho " + ServerPid + "\n");
        WriteExecutable(Path.Combine(bin, "sleep"), "#!/bin/sh\nexit 0\n");
        // /health answers with the version of the program in server/, as the server that launchd runs would.
        WriteExecutable(Path.Combine(bin, "curl"), $$"""
            #!/bin/sh
            out=
            for url; do
                [ "$last" != -o ] || out=$url
                last=$url
            done
            releases=https://github.com/nothisisnotdaniel/prwatch/releases
            case $url in
                "$releases/latest") printf '%s' "$releases/tag/v{{NewVersion}}" ;;
                "$releases/download/v{{NewVersion}}/"*) cp '{{release}}'/"${url##*/}" "$out" ;;
                http://127.0.0.1:8101/health)
                    version=$(sed -n 's/^# version //p' '{{Support}}/server/PRWatch')
                    [ "$version" != '{{(healthy ? "none" : NewVersion)}}' ] || exit 7
                    printf '{"version":"%s"}' "$version" ;;
                *) exit 6 ;;
            esac

            """.ReplaceLineEndings("\n"));
    }

    /// <summary>Runs the updater with only <c>HOME</c>, <c>TMPDIR</c> and the stand-ins' <c>PATH</c>; returns its
    /// log.</summary>
    private string RunUpdater()
    {
        string temp = Path.Combine(folder, "tmp");
        Directory.CreateDirectory(temp);
        Dictionary<string, string> env = new(StringComparer.Ordinal)
        {
            ["HOME"] = Home,
            ["TMPDIR"] = temp,
            ["PATH"] = Path.Combine(folder, "stand-ins") + ":/usr/bin:/bin",
        };
        (int code, string log, string error) = Run(
            ["/bin/sh", RepoFiles.PathOf("scripts/updater.sh"), "--factory-root", Path.Combine(folder, "root")],
            "", env, limit: UpdaterLimit);
        Assert.True(code == 0, error);
        return log;
    }

    private string ReadResult()
    {
        return File.ReadAllText(Path.Combine(Support, "update-result.json"));
    }

    private static string ProgramText(string program, string version)
    {
        return "#!/bin/sh\n# version " + version + "\n# " + program + "\n";
    }

    private static void WriteProgramFolder(string target, string version, params string[] programs)
    {
        Directory.CreateDirectory(Path.Combine(target, "wwwroot"));
        File.WriteAllText(Path.Combine(target, "wwwroot", "index.html"), version);
        foreach (string program in programs)
        {
            WriteExecutable(Path.Combine(target, program), ProgramText(program, version));
        }
    }

    private static string[] FilesIn(string target)
    {
        return
        [
            .. Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(target, file)).Order(StringComparer.Ordinal),
        ];
    }

    private static void CreatePrivateFolder(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private void WritePrivate(string name, string text)
    {
        string file = Path.Combine(Support, name);
        File.WriteAllText(file, text);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
