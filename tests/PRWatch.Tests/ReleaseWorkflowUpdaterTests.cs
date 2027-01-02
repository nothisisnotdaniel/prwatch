using System.Security.Cryptography;

namespace PRWatch.Tests;

/// <summary>An installed PRWatch of one program updates to a release of two (job 1055, AC-5): the real
/// <c>scripts/updater.sh</c> in a temp <c>HOME</c>, with a stand-in <c>launchctl</c>, <c>curl</c>, <c>lsof</c> and
/// <c>sleep</c> first on its <c>PATH</c>, so nothing of this Mac's own install, launchd or the network is
/// touched. It runs on macOS only, as the updater does. The same stand-ins serve the tests of the pinned certificate
/// (job 1103, AC-2, AC-7 and AC-9), for the updater and for <c>launch-agent.sh install --release</c>.</summary>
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

    [MacFact(SkipReasons.MacScripts)]
    public void Updater_BringsTheWorkerToAnInstallOfOneProgram()
    {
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

    [MacTheory(SkipReasons.MacScripts)]
    [InlineData("before")]
    [InlineData("after")]
    public void Updater_WithTheContainerInTheRelease_InstallsTheMacFile_AndNeverLoadsTheContainer(string container)
    {
        ArrangeUpdate(healthy: true, container: container);

        string log = RunUpdater();

        Assert.EndsWith(" updated v" + OldVersion + " v" + NewVersion + "\n", log, StringComparison.Ordinal);
        Assert.Equal(["PRWatch", "PRWatch.Worker", "wwwroot/index.html"], FilesIn(Path.Combine(Support, "server")));
        string calls = File.ReadAllText(Path.Combine(folder, "curl-calls"));
        Assert.Contains("/prwatch-" + NewVersion + "-osx-arm64.tar.gz\n", calls, StringComparison.Ordinal);
        Assert.DoesNotContain("linux", calls, StringComparison.Ordinal);
    }

    [MacFact(SkipReasons.MacScripts)]
    public void Updater_AfterAFailedHealthCheck_PutsTheOldFolderBackWhole()
    {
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

    // --- job 1103: the pinned certificate --------------------------------------------------------

    /// <summary>What the release's worker is, by the stand-in <c>codesign</c>, which accepts every other file. A
    /// <c>real</c> worker is a Mach-O file that the real <c>codesign</c> judges.</summary>
    public static TheoryData<string, string> BadWorkers()
    {
        TheoryData<string, string> cases = [];
        foreach (string script in new[] { "updater", "installer" })
        {
            foreach (string worker in new[] { "unsigned", "other certificate", "missing", "real ad hoc", "real unsigned" })
            {
                cases.Add(script, worker);
            }
        }

        return cases;
    }

    [MacTheory(SkipReasons.MacScripts)]
    [MemberData(nameof(BadWorkers))]
    public void WithAFingerprint_ABadWorkerIsRefused_AndTheInstalledVersionStays(string script, string worker)
    {
        ArrangeUpdate(healthy: true, worker);
        WriteCodesign(worker);

        AssertRefused(script, Fingerprint + "\n");

        string worked = Assert.Single(CallsOf("codesign"), call => call.EndsWith("/PRWatch|", StringComparison.Ordinal));
        Assert.Contains("|-R=identifier \"PRWatch\" and certificate leaf = H\"" + Fingerprint + "\"|", worked, StringComparison.Ordinal);
        Assert.Equal(worker == "missing" ? 0 : 1,
            CallsOf("codesign").Count(call => call.EndsWith("/PRWatch.Worker|", StringComparison.Ordinal)));
    }

    [MacTheory(SkipReasons.MacScripts)]
    [InlineData("updater")]
    [InlineData("installer")]
    public void WithAFingerprint_ASignedWorkerIsInstalled(string script)
    {
        ArrangeUpdate(healthy: true);
        WriteCodesign("good");

        (int code, string output, string error) = RunScriptWith(script, Fingerprint + "\n");

        Assert.True(code == 0, error);
        Assert.Contains(script == "updater" ? " updated " : "Installed v" + NewVersion, output, StringComparison.Ordinal);
        Assert.Equal(ProgramText("PRWatch.Worker", NewVersion), File.ReadAllText(Path.Combine(Support, "server", "PRWatch.Worker")));
        string call = Assert.Single(CallsOf("codesign"), call => call.EndsWith("/PRWatch.Worker|", StringComparison.Ordinal));
        Assert.StartsWith(
            "--verify|--strict|-R=identifier \"PRWatch.Worker\" and certificate leaf = H\"" + Fingerprint + "\"|",
            call, StringComparison.Ordinal);
    }

    [MacTheory(SkipReasons.MacScripts)]
    [InlineData("updater")]
    [InlineData("installer")]
    public void WithoutAFingerprint_AnUnsignedReleaseIsInstalled_WithNoCodesignCall(string script)
    {
        ArrangeUpdate(healthy: true);
        WriteCodesign("unsigned");

        (int code, _, string error) = RunScriptWith(script, null);

        Assert.True(code == 0, error);
        Assert.Equal(ProgramText("PRWatch.Worker", NewVersion), File.ReadAllText(Path.Combine(Support, "server", "PRWatch.Worker")));
        Assert.Empty(CallsOf("codesign"));
    }

    public static TheoryData<string, string> BadFingerprintsPerScript()
    {
        TheoryData<string, string> cases = [];
        foreach (string script in new[] { "updater", "installer" })
        {
            foreach (string kind in BadFingerprints)
            {
                cases.Add(script, kind);
            }
        }

        return cases;
    }

    [MacTheory(SkipReasons.MacScripts)]
    [MemberData(nameof(BadFingerprintsPerScript))]
    public void WithABrokenFingerprint_NothingIsDownloaded_AndTheInstalledVersionStays(string script, string kind)
    {
        ArrangeUpdate(healthy: true);
        WriteCodesign("good");

        AssertRefused(script, kind);

        Assert.Empty(CallsOf("codesign"));
        Assert.DoesNotContain(CallsOf("curl"), url => url.Contains("/download/", StringComparison.Ordinal));
    }

    /// <summary>Runs <paramref name="script"/> with the fingerprint file <paramref name="fingerprint"/> and checks that
    /// it refuses the release and leaves the old version as it was.</summary>
    private void AssertRefused(string script, string fingerprint)
    {
        string plist = File.ReadAllText(ServerPlist);

        (int code, string output, string error) = RunScriptWith(script, fingerprint);

        if (script == "updater")
        {
            Assert.True(code == 0, error);
            Assert.Contains(" check_failed", output, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(1, code);
            Assert.EndsWith("Nothing was changed.\n", error, StringComparison.Ordinal);
        }

        string server = Path.Combine(Support, "server");
        Assert.Equal(["PRWatch", "wwwroot/index.html"], FilesIn(server));
        Assert.Equal(ProgramText("PRWatch", OldVersion), File.ReadAllText(Path.Combine(server, "PRWatch")));
        Assert.Equal(plist, File.ReadAllText(ServerPlist));
        Assert.Equal("v" + OldVersion + "\n", File.ReadAllText(Path.Combine(Support, "installed-release")));
        Assert.False(File.Exists(Path.Combine(folder, "booted-out")));
    }

    /// <summary>The updater reads the fingerprint in the support folder; the installer the one of its repository, here a
    /// copy of the two scripts. <paramref name="fingerprint"/> is the file's text or a kind of
    /// <see cref="BadFingerprints"/>; null means no file.</summary>
    private (int Code, string Stdout, string Stderr) RunScriptWith(string script, string? fingerprint)
    {
        string repo = Path.Combine(folder, "root", "PRWatch");
        string home = script == "updater" ? Support : repo;
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        File.WriteAllText(Path.Combine(repo, "PRWatch.slnx"), "<Solution />\n");
        foreach (string name in new[] { "launch-agent.sh", "updater.sh" })
        {
            File.WriteAllBytes(Path.Combine(repo, "scripts", name), File.ReadAllBytes(RepoFiles.PathOf("scripts/" + name)));
        }

        if (fingerprint is not null)
        {
            WriteFingerprint(home, fingerprint);
        }

        string temp = Path.Combine(folder, "tmp");
        Directory.CreateDirectory(temp);
        Dictionary<string, string> env = new(StringComparer.Ordinal)
        {
            ["HOME"] = Home,
            ["TMPDIR"] = temp,
            ["PATH"] = Path.Combine(folder, "stand-ins") + ":/usr/bin:/bin",
        };
        string root = Path.Combine(folder, "root");
        string[] arguments = script == "updater"
            ? [Path.Combine(repo, "scripts", "updater.sh"), "--factory-root", root]
            : [Path.Combine(repo, "scripts", "launch-agent.sh"), "install", "--release", "v" + NewVersion, "--factory-root", root];
        return Run(["/bin/sh", .. arguments], "", env, limit: UpdaterLimit);
    }

    /// <summary>A <c>codesign</c> that logs its arguments and accepts every file but the worker, which it judges as
    /// <paramref name="worker"/> says.</summary>
    private void WriteCodesign(string worker)
    {
        string judge = worker switch
        {
            "unsigned" => "exit 1",
            // Signed, but not with the certificate asked for.
            "other certificate" => "case \"$*\" in *'certificate leaf'*) exit 3 ;; esac",
            "real ad hoc" or "real unsigned" => "exec /usr/bin/codesign \"$@\"",
            _ => "exit 0",
        };
        WriteExecutable(Path.Combine(folder, "stand-ins", "codesign"),
            "#!/bin/sh\nprintf '%s|' \"$@\" >>'" + folder + "/codesign-calls'\necho >>'" + folder + "/codesign-calls'\n"
            + "case \"$*\" in\n    */PRWatch.Worker) " + judge + " ;;\nesac\nexit 0\n");
    }

    private string[] CallsOf(string program)
    {
        string log = Path.Combine(folder, program + "-calls");
        return File.Exists(log) ? File.ReadAllLines(log) : [];
    }

    /// <summary>Puts the worker of the release in <paramref name="target"/> into the state that
    /// <paramref name="worker"/> names.</summary>
    private void ArrangeWorker(string target, string worker)
    {
        string file = Path.Combine(target, "PRWatch.Worker");
        if (worker == "missing")
        {
            File.Delete(file);
        }
        else if (worker.StartsWith("real ", StringComparison.Ordinal))
        {
            File.WriteAllBytes(file, File.ReadAllBytes("/bin/echo"));
            string[] change = worker == "real ad hoc"
                ? ["--force", "--sign", "-", "--identifier", "PRWatch.Worker"]
                : ["--remove-signature"];
            (int code, _, string error) = Run(["/usr/bin/codesign", .. change, file], "", []);
            Assert.True(code == 0, error);
        }
    }

    /// <summary>An install of the old version with <c>PRWatch</c> alone, the new release with both programs and the
    /// stand-ins. With <paramref name="healthy"/> <c>false</c> the new version never answers <c>/health</c>.</summary>
    /// <param name="healthy">Whether the new version answers.</param>
    /// <param name="worker">The kind of the release's worker program.</param>
    /// <param name="container">Where the line of the Linux container stands in <c>SHA256SUMS</c>.</param>
    private void ArrangeUpdate(bool healthy, string worker = "good", string container = "after")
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
        ArrangeWorker(Path.Combine(release, name), worker);
        string tarball = name + ".tar.gz";
        (int code, _, string error) = Run(["/usr/bin/tar", "-czf", tarball, name], "", [], release);
        Assert.True(code == 0, error);
        string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(release, tarball))));
        // Every release also holds the Linux container (docs/container.md), which the Mac must leave alone.
        string image = "prwatch-" + NewVersion + "-linux-arm64.tar.gz";
        byte[] imageBytes = System.Text.Encoding.UTF8.GetBytes("the container of the page");
        File.WriteAllBytes(Path.Combine(release, image), imageBytes);
        string macLine = hash + "  " + tarball + "\n";
        string imageLine = Convert.ToHexStringLower(SHA256.HashData(imageBytes)) + "  " + image + "\n";
        File.WriteAllText(
            Path.Combine(release, "SHA256SUMS"), container == "before" ? imageLine + macLine : macLine + imageLine);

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
                    case $3 in
                        '{{ServerPlist}}' | */local.prwatch.updater.plist) ;;
                        *) exit 5 ;;
                    esac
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
            printf '%s\n' "$url" >>'{{folder}}/curl-calls'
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
