using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace PRWatch.Tests;

/// <summary><c>.github/workflows/release.yml</c> read as text, plus runs of
/// <c>.github/scripts/release-version.sh</c> and of the release job's check and create steps, each in its own
/// temp folder with only <c>PATH=/usr/bin:/bin</c> (and fakes) in its environment.</summary>
/// <remarks>These tests need <c>/bin/bash</c> and Unix file modes, so they do not run on Windows. CI and releases
/// run on macOS only.</remarks>
public sealed partial class ReleaseWorkflowTests : IDisposable
{
    internal const string RoomKitScript = ".github/scripts/check-roomkit.sh";

    /// <summary>The whole step that runs the one copy of the RoomKit check, in every macOS and Linux job.</summary>
    internal const string RoomKitCheck =
        "      - name: Check the RoomKit package\n        env:\n          GH_TOKEN: ${{ github.token }}\n" +
        "        run: bash " + RoomKitScript + " shasum\n";

    internal const string RoomKitCheckOnWindows =
        "      - name: Check the RoomKit package\n        shell: bash\n        env:\n          GH_TOKEN: ${{ github.token }}\n" +
        "        run: bash " + RoomKitScript + " sha256sum\n";

    /// <summary>The Test step of <c>ci.yml</c> and <c>release.yml</c>: a test that hangs for 5 min fails the run
    /// and the log names it, with no dump.</summary>
    internal const string TestCommand =
        "dotnet test --no-build --blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none";

    private const string WorkflowPath = ".github/workflows/release.yml";
    private const string ScriptPath = ".github/scripts/release-version.sh";
    private const string DevelopScriptPath = ".github/scripts/develop-version.sh";
    private const string OldPrereleasesPath = ".github/scripts/old-prereleases.sh";
    private const string MergedPrCondition =
        "github.event.pull_request.merged == true && github.event.pull_request.head.ref == 'develop' && github.event.pull_request.head.repo.full_name == github.repository";
    private const string Target = "0123456789abcdef0123456789abcdef01234567";
    private static readonly TimeSpan ProcessLimit = TimeSpan.FromSeconds(10);

    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-release-").FullName;

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void Trigger_IsOnlyAPushToDevelopOrAPrClosedIntoMain()
    {
        string workflow = Workflow();

        Assert.Contains(
            "\non:\n  push:\n    branches:\n      - \"develop\"\n    paths-ignore:\n      - \"backlog.md\"\n      - \"backlog/**\"\n  pull_request:\n    types:\n      - \"closed\"\n    branches:\n      - \"main\"\n\npermissions: {}\n",
            workflow,
            StringComparison.Ordinal);
        Assert.DoesNotContain("\n    tags:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("pull_request_target", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("workflow_dispatch", workflow, StringComparison.Ordinal);
        Assert.Equal(["version", "macos-tests", "macos", "verify", "linux", "linux-verify", "release", "prune"], JobNames(workflow));
    }

    [Fact]
    public void Permissions_OnlyReleaseAndPruneCanWrite_AndOnlyTheBuildJobsReadPackages()
    {
        string workflow = Workflow();

        Assert.Equal(["contents: read"], Permissions(Job(workflow, "version")));
        Assert.Equal(["contents: read", "packages: read"], Permissions(Job(workflow, "macos-tests")));
        Assert.Equal(["contents: read", "packages: read"], Permissions(Job(workflow, "macos")));
        Assert.Equal(["contents: read", "packages: read"], Permissions(Job(workflow, "verify")));
        Assert.Equal(["contents: read", "packages: read"], Permissions(Job(workflow, "linux")));
        Assert.Equal(["contents: read", "packages: read"], Permissions(Job(workflow, "linux-verify")));
        Assert.Equal(
            ["contents: write", "id-token: write", "attestations: write"], Permissions(Job(workflow, "release")));
        Assert.Equal(["contents: write"], Permissions(Job(workflow, "prune")));
        Assert.Equal(1, Count(workflow, "      id-token: write\n"));
        Assert.Equal(1, Count(workflow, "      attestations: write\n"));
        Assert.Equal(2, Count(workflow, "      contents: write\n"));
        int permissionLines = workflow.Split('\n').Count(line => line.TrimStart().StartsWith("permissions:", StringComparison.Ordinal));
        Assert.Equal(9, permissionLines);
        foreach (string job in new[] { "version", "macos-tests", "macos", "verify", "linux", "linux-verify" })
        {
            Assert.DoesNotContain("write", string.Join('\n', Permissions(Job(workflow, job))), StringComparison.Ordinal);
        }

        Assert.Equal(5, Count(workflow, "      packages: "));
        Assert.DoesNotContain("packages: write", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Version_IfAndCheckStep_RequireAMergedDevelopPrOfThisRepoOnArm64()
    {
        string version = Job(Workflow(), "version");

        Assert.Contains(
            "    if: github.event_name == 'push' || (" + MergedPrCondition + ")\n",
            version,
            StringComparison.Ordinal);
        string checkout = Step(version, "Check out");
        Assert.Contains("persist-credentials: false", checkout, StringComparison.Ordinal);
        Assert.Contains("fetch-depth: 0", checkout, StringComparison.Ordinal);
        Assert.Contains("ref: ${{ github.event.pull_request.merge_commit_sha }}", checkout, StringComparison.Ordinal);
        Assert.Contains("MERGE_SHA: ${{ github.event.pull_request.merge_commit_sha }}", version, StringComparison.Ordinal);

        Assert.Equal("Check the event", StepNames(version)[1]);
        string check = Step(version, "Check the event");
        string[] conditions =
        [
            "if [ \"$(uname -m)\" != \"arm64\" ]; then",
            "if [ \"$PR_MERGED\" != \"true\" ]; then",
            "if [ \"$PR_HEAD_REF\" != \"develop\" ]; then",
            "if [ \"$PR_HEAD_REPO\" != \"$GITHUB_REPOSITORY\" ]; then",
            "'' | *[!0-9a-f]*)",
            "if [ \"${#MERGE_SHA}\" -ne 40 ]; then",
            "if [ \"$(git rev-parse HEAD)\" != \"$MERGE_SHA\" ]; then",
            "if ! git merge-base --is-ancestor \"$MERGE_SHA\" origin/main; then",
        ];
        foreach (string condition in conditions)
        {
            int at = check.IndexOf(condition, StringComparison.Ordinal);
            Assert.True(at >= 0, condition);
            int exit = check.IndexOf("exit 1", at, StringComparison.Ordinal);
            int end = check.IndexOf(condition.StartsWith("if", StringComparison.Ordinal) ? "fi\n" : ";;", at, StringComparison.Ordinal);
            Assert.True(exit > at && exit < end, condition);
        }
    }

    [Fact]
    public void Version_CallsTheScriptWithTheTitleFromEnv_AndGivesBothOutputs()
    {
        string version = Job(Workflow(), "version");

        Assert.Contains("      PR_TITLE: ${{ github.event.pull_request.title }}\n", version, StringComparison.Ordinal);
        string step = Step(version, "Version");
        Assert.Contains("id: version", step, StringComparison.Ordinal);
        Assert.Contains(
            "if ! RELEASE_VERSION=\"$(printf '%s\\n' \"$TAGS\" | sh .github/scripts/release-version.sh \"$PR_TITLE\")\"; then",
            step,
            StringComparison.Ordinal);
        Assert.Contains("RELEASE_TARGET=\"$MERGE_SHA\"", step, StringComparison.Ordinal);
        Assert.Contains("echo \"RELEASE_VERSION=$RELEASE_VERSION\" >> \"$GITHUB_OUTPUT\"", step, StringComparison.Ordinal);
        Assert.Contains("echo \"RELEASE_TARGET=$RELEASE_TARGET\" >> \"$GITHUB_OUTPUT\"", step, StringComparison.Ordinal);
        Assert.Contains("      release_version: ${{ steps.version.outputs.RELEASE_VERSION }}\n", version, StringComparison.Ordinal);
        Assert.Contains("      release_target: ${{ steps.version.outputs.RELEASE_TARGET }}\n", version, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_IsControlRoomsCopyWithOnlyTheNameChanged()
    {
        string script = RepoFiles.Read(ScriptPath);

        Assert.StartsWith("#!/bin/sh\n", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ControlRoom", script, StringComparison.Ordinal);
        Assert.Contains("# Prints the version of a PRWatch release PR from its title", script, StringComparison.Ordinal);
        Assert.Contains("PRWatch makes no develop releases", script, StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("release v0.1.0", "", 0, "0.1.0\n")]
    [InlineData("release v1.2.0-rc.1", "v1.1.0\n", 0, "1.2.0-rc.1\n")]
    [InlineData("release v0.1.1", "v0.1.0\nv0.0.9\n", 0, "0.1.1\n")]
    [InlineData("release v0.1.0", "v0.0.9\nv0.1.0\n", 1, "")]
    [InlineData("release v0.1.0", "v0.1.0", 1, "")]
    [InlineData("Release v0.1.0", "", 1, "")]
    [InlineData("release 0.1.0", "", 1, "")]
    [InlineData("release v0.1", "", 1, "")]
    [InlineData("release v01.0.0", "", 1, "")]
    [InlineData("release v0.1.0+build.1", "", 1, "")]
    [InlineData("release v0.1.0-develop.3", "", 1, "")]
    [InlineData(" release v0.1.0", "", 1, "")]
    [InlineData("release v0.1.0 ", "", 1, "")]
    [InlineData("release v0.1.0\n", "", 1, "")]
    [InlineData("release v0.1.0\nrelease v0.2.0", "", 1, "")]
    [InlineData("release v0.1.0\r", "", 1, "")]
    [InlineData("", "", 1, "")]
    public void Script_PrintsTheVersionOnlyForAnExactNewReleaseTitle(string title, string tags, int exit, string stdout)
    {
        string script = RepoFiles.PathOf(ScriptPath);

        (int code, string output, _) = Run(["/bin/sh", script, title], tags, []);

        Assert.Equal(exit, code);
        Assert.Equal(stdout, output);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Script_WithoutATitleArgument_Refuses()
    {
        (int code, string output, _) = Run(["/bin/sh", RepoFiles.PathOf(ScriptPath)], "", []);

        Assert.Equal(1, code);
        Assert.Equal("", output);
    }

    [Fact]
    public void BuildJobs_RestoreThenCheckRoomKitLikeCi_BeforeAnyOtherDotnet()
    {
        string workflow = Workflow();

        Assert.Equal(5, Count(workflow, RoomKitCheck));
        const string LinuxRestore = "run: dotnet restore src/PRWatch -r linux-arm64 -p:PageOnly=true\n";
        foreach ((string name, string runner, string restoreRun) in new[]
        {
            ("macos-tests", "macos-15", "run: dotnet restore\n"),
            ("macos", "macos-15", "run: dotnet restore src/PRWatch -r osx-arm64\n"),
            ("verify", "macos-15", "run: dotnet restore src/PRWatch -r osx-arm64\n"),
            ("linux", "ubuntu-24.04-arm", LinuxRestore),
            ("linux-verify", "ubuntu-24.04-arm", LinuxRestore),
        })
        {
            string job = Job(workflow, name);
            List<string> steps = StepNames(job);
            Assert.Equal(steps.IndexOf("Restore") + 1, steps.IndexOf("Check the RoomKit package"));
            Assert.Equal(
                "      - name: Restore\n        env:\n          " +
                    "NuGetPackageSourceCredentials_github: Username=github;Password=${{ secrets.GITHUB_TOKEN }}\n        " +
                    restoreRun,
                Step(job, "Restore"));
            Assert.Equal(RoomKitCheck, Step(job, "Check the RoomKit package"));
            int restoreAt = job.IndexOf("      - name: Restore\n", StringComparison.Ordinal);
            int checkAt = job.IndexOf(RoomKitCheck, StringComparison.Ordinal);
            List<string> dotnets = [.. RunBlocks(job).Where(run => run.StartsWith("run: dotnet ", StringComparison.Ordinal))];
            Assert.Equal(restoreRun.TrimEnd('\n'), dotnets[0]);
            int firstOther = job.IndexOf(dotnets[1], StringComparison.Ordinal);
            Assert.True(restoreAt > 0 && checkAt > restoreAt && firstOther > checkAt, name);
            foreach (string run in dotnets.Skip(1))
            {
                Assert.True(run.Contains(" --no-restore", StringComparison.Ordinal) || run.Contains(" --no-build", StringComparison.Ordinal), run);
            }

            Assert.Equal(1, Count(job, "NuGetPackageSourceCredentials_github: "));
            Assert.Equal(1, Count(job, "GH_TOKEN"));
            Assert.Contains("    runs-on: " + runner + "\n", job, StringComparison.Ordinal);
            string checkout = Step(job, StepNames(job)[0]);
            Assert.Contains("ref: ${{ needs.version.outputs.release_target }}", checkout, StringComparison.Ordinal);
            Assert.Contains("persist-credentials: false", checkout, StringComparison.Ordinal);
        }
    }

    /// <summary>Goes through every job, so a new one that restores can't leave the check out.</summary>
    [Fact]
    public void EveryJobThatRestores_RunsTheRoomKitCheckNext_AndNoOtherJobDoes()
    {
        int checks = 0;
        foreach (string file in new[] { ".github/workflows/ci.yml", ".github/workflows/release.yml" })
        {
            string workflow = RepoFiles.Read(file);
            foreach (string name in JobNames(workflow))
            {
                string job = Job(workflow, name);
                if (!job.Contains("dotnet restore", StringComparison.Ordinal))
                {
                    Assert.False(job.Contains("check-roomkit.sh", StringComparison.Ordinal), name);
                    continue;
                }

                List<string> steps = StepNames(job);
                Assert.True(steps.IndexOf("Restore") >= 0, name);
                Assert.Equal("Check the RoomKit package", steps[steps.IndexOf("Restore") + 1]);
                Assert.Equal(name == "test-windows" ? RoomKitCheckOnWindows : RoomKitCheck, Step(job, "Check the RoomKit package"));
                Assert.Equal(1, Count(job, "check-roomkit.sh"));
                Assert.Equal(1, Count(job, "GH_TOKEN"));
                checks++;
            }
        }

        Assert.Equal(8, checks);
    }

    [Fact]
    public void RoomKitCheck_StandsOnlyInItsScript()
    {
        string[] holders =
        [
            .. Directory.EnumerateFiles(RepoFiles.PathOf(".github"), "*", SearchOption.AllDirectories)
                .Where(file => File.ReadLines(file).Any(line =>
                    !line.TrimStart().StartsWith('#') &&
                    (line.Contains("nothisisnotdaniel/roomkit", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("roomkit.sha256", StringComparison.OrdinalIgnoreCase))))
                .Select(file => Path.GetRelativePath(RepoFiles.Root, file).Replace(Path.DirectorySeparatorChar, '/')),
        ];

        Assert.Equal([RoomKitScript], holders);
    }

    [Fact]
    public void Workflow_HasNoFolderFeedOrControlRoomRelease()
    {
        string workflow = Workflow();

        Assert.DoesNotContain("gh release download", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("nothisisnotdaniel/controlroom", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("RoomKit/feed", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Jobs_RunInOrder_TestsBuildThenTestBeforeThePublish()
    {
        string workflow = Workflow();
        string tests = Job(workflow, "macos-tests");

        Assert.Contains("    needs: version\n", tests, StringComparison.Ordinal);
        Assert.Contains("    needs: [version, macos-tests]\n", Job(workflow, "macos"), StringComparison.Ordinal);
        Assert.Contains("    needs: [version, macos]\n", Job(workflow, "verify"), StringComparison.Ordinal);
        Assert.Contains("    needs: [version, macos-tests]\n", Job(workflow, "linux"), StringComparison.Ordinal);
        Assert.Contains("    needs: [version, linux]\n", Job(workflow, "linux-verify"), StringComparison.Ordinal);
        Assert.Contains(
            "    needs: [version, macos, verify, linux, linux-verify]\n", Job(workflow, "release"), StringComparison.Ordinal);
        Assert.Equal(["run: dotnet restore", "run: dotnet build -warnaserror --no-restore", "run: " + TestCommand], RunBlocks(tests).Where(run => run.StartsWith("run: dotnet", StringComparison.Ordinal)));
        Assert.True(
            tests.IndexOf("run: dotnet build -warnaserror --no-restore", StringComparison.Ordinal) <
            tests.IndexOf("run: " + TestCommand, StringComparison.Ordinal));
    }

    [Fact]
    public void TestSteps_FailFastOnAHangingTest_InBothWorkflows()
    {
        string ci = RepoFiles.Read(".github/workflows/ci.yml");

        Assert.Equal("      - name: Test\n        run: " + TestCommand + "\n", Step(Job(Workflow(), "macos-tests"), "Test"));
        Assert.Equal("      - name: Test\n        run: " + TestCommand + "\n", Step(Job(ci, "test"), "Test"));
        Assert.Equal(1, Workflow().Split('\n').Count(line => line.Contains("dotnet test", StringComparison.Ordinal)));
        // In the macOS and the Windows job (WindowsCiTests).
        Assert.Equal(2, ci.Split('\n').Count(line => line.Contains("dotnet test", StringComparison.Ordinal)));
    }

    [Fact]
    public void EveryReleaseJob_HasATimeBound_AndTheTestsMatchCi()
    {
        string workflow = Workflow();

        Assert.Equal(["version", "macos-tests", "macos", "verify", "linux", "linux-verify", "release", "prune"], JobNames(workflow));
        foreach (string job in JobNames(workflow))
        {
            int minutes = TimeoutMinutes(Job(workflow, job));
            Assert.InRange(minutes, 1, 60);
        }

        Assert.Equal(30, TimeoutMinutes(Job(workflow, "macos-tests")));
        Assert.Equal(30, TimeoutMinutes(Job(RepoFiles.Read(".github/workflows/ci.yml"), "test")));
    }

    /// <summary>The job's one <c>    timeout-minutes: n</c> line, as a number.</summary>
    private static int TimeoutMinutes(string job)
    {
        string[] bounds = [.. job.Split('\n').Where(line => line.StartsWith("    timeout-minutes: ", StringComparison.Ordinal))];
        string bound = Assert.Single(bounds);
        return int.Parse(bound["    timeout-minutes: ".Length..], System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void PublishStepsExplainTheSharedOutputFolder()
    {
        string workflow = Workflow();
        string macos = PublishComment(Job(workflow, "macos"));

        Assert.Contains("$RUNNER_TEMP/publish", macos, StringComparison.Ordinal);
        Assert.Contains("Smoke check", macos, StringComparison.Ordinal);
        Assert.Contains("Pack", macos, StringComparison.Ordinal);
        Assert.Equal(macos, PublishComment(Job(workflow, "verify")));
    }

    private static string PublishComment(string job)
    {
        string[] lines = job.Split('\n');
        int publish = Array.IndexOf(lines, "      - name: Publish");
        Assert.True(publish > 0);
        int start = publish;
        while (start > 0 && lines[start - 1].StartsWith("      #", StringComparison.Ordinal))
        {
            start--;
        }

        return string.Join('\n', lines[start..publish]);
    }

    [Fact]
    public void Macos_PublishesSmokeChecksPacksAndHashes()
    {
        string macos = Job(Workflow(), "macos");

        Assert.Contains("      RELEASE_VERSION: ${{ needs.version.outputs.release_version }}\n", macos, StringComparison.Ordinal);
        Assert.Contains(
            "run: dotnet publish src/PRWatch -c Release -r osx-arm64 --self-contained --no-restore -p:Version=\"$RELEASE_VERSION\" -p:ContinuousIntegrationBuild=true -o \"$RUNNER_TEMP/publish\"\n",
            Step(macos, "Publish"),
            StringComparison.Ordinal);

        string smoke = Step(macos, "Smoke check the published app");
        Assert.Contains("ACTUAL=\"$(\"$RUNNER_TEMP/publish/PRWatch\" version)\"", smoke, StringComparison.Ordinal);
        Assert.Contains("if [ \"$ACTUAL\" != \"PRWatch $RELEASE_VERSION\" ]; then", smoke, StringComparison.Ordinal);
        Assert.Contains("exit 1", smoke, StringComparison.Ordinal);

        string pack = Step(macos, "Pack");
        Assert.Contains("COPYFILE_DISABLE: \"1\"", pack, StringComparison.Ordinal);
        string[] packLines =
        [
            "NAME=\"prwatch-$RELEASE_VERSION-osx-arm64\"",
            "mv \"$RUNNER_TEMP/publish\" \"$RUNNER_TEMP/pack/$NAME\"",
            "if [ ! -f \"$RUNNER_TEMP/pack/$NAME/wwwroot/index.html\" ]; then",
            "if [ -f scripts/updater.sh ]; then",
            "cp scripts/updater.sh \"$RUNNER_TEMP/pack/$NAME/updater.sh\"",
            "chmod 0755 \"$RUNNER_TEMP/pack/$NAME/updater.sh\"",
            "echo \"::warning::scripts/updater.sh is missing, so this tarball ships without the updater\"",
            "tar -czf \"dist/$NAME.tar.gz\" -C \"$RUNNER_TEMP/pack\" \"$NAME\"",
        ];
        AssertInOrder(pack, packLines);

        string hash = Step(macos, "Hash the tarball");
        Assert.Contains("id: hash", hash, StringComparison.Ordinal);
        Assert.Contains(
            "TARBALL_SHA256=\"$(shasum -a 256 \"dist/prwatch-$RELEASE_VERSION-osx-arm64.tar.gz\" | cut -d ' ' -f 1)\"",
            hash,
            StringComparison.Ordinal);
        Assert.Contains("echo \"tarball_sha256=$TARBALL_SHA256\" >> \"$GITHUB_OUTPUT\"", hash, StringComparison.Ordinal);
        Assert.Contains("      tarball_sha256: ${{ steps.hash.outputs.tarball_sha256 }}\n", macos, StringComparison.Ordinal);

        string save = Step(macos, "Save the tarball");
        Assert.Contains("name: macos-release", save, StringComparison.Ordinal);
        Assert.Contains("path: dist/prwatch-${{ env.RELEASE_VERSION }}-osx-arm64.tar.gz\n", save, StringComparison.Ordinal);
        Assert.Contains("if-no-files-found: error", save, StringComparison.Ordinal);
        AssertInOrder(macos,
            [
                "- name: Publish", "- name: Sign", "- name: Verify signature", "- name: Remove signing keychain",
                "- name: Smoke check", "- name: Pack", "- name: Hash", "- name: Save",
            ]);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Pack_WithAndWithoutUpdater_MakesOneTopFolder()
    {
        string pack = RunScript(Step(Job(Workflow(), "macos"), "Pack"));
        string temp = Path.Combine(folder, "runner");
        string work = Path.Combine(folder, "work");
        Directory.CreateDirectory(Path.Combine(temp, "publish", "wwwroot"));
        File.WriteAllText(Path.Combine(temp, "publish", "wwwroot", "index.html"), "<!doctype html>\n");
        WritePrograms(Path.Combine(temp, "publish"), "PRWatch", "PRWatch.Worker");
        Directory.CreateDirectory(Path.Combine(work, "scripts"));
        string scriptFile = WriteScript(pack);
        Dictionary<string, string> env = new() { ["RELEASE_VERSION"] = "0.1.0", ["RUNNER_TEMP"] = temp, ["COPYFILE_DISABLE"] = "1" };

        (int code, string output, _) = Run(["/bin/bash", "-e", scriptFile], "", env, work);

        Assert.Equal(0, code);
        Assert.Contains("::warning::scripts/updater.sh is missing", output, StringComparison.Ordinal);
        (int listCode, string list, _) = Run(["/usr/bin/tar", "-tzf", Path.Combine(work, "dist", "prwatch-0.1.0-osx-arm64.tar.gz")], "", [], work);
        Assert.Equal(0, listCode);
        string[] entries = list.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.All(entries, entry => Assert.StartsWith("prwatch-0.1.0-osx-arm64/", entry, StringComparison.Ordinal));
        Assert.Contains("prwatch-0.1.0-osx-arm64/wwwroot/index.html", entries);
        Assert.DoesNotContain(entries, entry => entry.EndsWith("updater.sh", StringComparison.Ordinal));

        Directory.Delete(Path.Combine(work, "dist"), recursive: true);
        Directory.Delete(Path.Combine(temp, "pack"), recursive: true);
        Directory.CreateDirectory(Path.Combine(temp, "publish", "wwwroot"));
        File.WriteAllText(Path.Combine(temp, "publish", "wwwroot", "index.html"), "<!doctype html>\n");
        WritePrograms(Path.Combine(temp, "publish"), "PRWatch", "PRWatch.Worker");
        File.WriteAllText(Path.Combine(work, "scripts", "updater.sh"), "#!/bin/sh\n");

        (int withCode, string withOutput, _) = Run(["/bin/bash", "-e", scriptFile], "", env, work);

        Assert.Equal(0, withCode);
        Assert.DoesNotContain("::warning::", withOutput, StringComparison.Ordinal);
        string updater = Path.Combine(temp, "pack", "prwatch-0.1.0-osx-arm64", "updater.sh");
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead |
                UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
                File.GetUnixFileMode(updater));
        }

        (_, string withList, _) = Run(["/usr/bin/tar", "-tzf", Path.Combine(work, "dist", "prwatch-0.1.0-osx-arm64.tar.gz")], "", [], work);
        Assert.Contains("prwatch-0.1.0-osx-arm64/updater.sh", withList.Split('\n'));
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Pack_WithoutIndexHtml_Fails()
    {
        string pack = RunScript(Step(Job(Workflow(), "macos"), "Pack"));
        string temp = Path.Combine(folder, "runner");
        string work = Path.Combine(folder, "work");
        Directory.CreateDirectory(Path.Combine(temp, "publish"));
        Directory.CreateDirectory(work);
        Dictionary<string, string> env = new() { ["RELEASE_VERSION"] = "0.1.0", ["RUNNER_TEMP"] = temp };

        (int code, _, string error) = Run(["/bin/bash", "-e", WriteScript(pack)], "", env, work);

        Assert.Equal(1, code);
        Assert.Contains("no wwwroot/index.html", error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(work, "dist", "prwatch-0.1.0-osx-arm64.tar.gz")));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("PRWatch")]
    [InlineData("PRWatch.Worker")]
    public void Pack_WithoutOneOfThePrograms_Fails(string missing)
    {
        foreach (string job in new[] { "macos", "verify" })
        {
            string pack = RunScript(Step(Job(Workflow(), job), "Pack"));
            string temp = Path.Combine(folder, job);
            string work = Path.Combine(folder, job + "-work");
            string publish = Path.Combine(temp, "publish");
            Directory.CreateDirectory(Path.Combine(publish, "wwwroot"));
            File.WriteAllText(Path.Combine(publish, "wwwroot", "index.html"), "<!doctype html>\n");
            WritePrograms(publish, missing == "PRWatch" ? "PRWatch.Worker" : "PRWatch");
            Directory.CreateDirectory(work);
            Dictionary<string, string> env = new() { ["RELEASE_VERSION"] = "0.1.0", ["RUNNER_TEMP"] = temp };

            (int code, _, string error) = Run(["/bin/bash", "-e", WriteScript(pack)], "", env, work);

            Assert.Equal(1, code);
            Assert.Contains("no program " + missing + "\n", error, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(work, "dist", "prwatch-0.1.0-osx-arm64.tar.gz")));
        }
    }

    /// <summary>The smoke check itself, run in both jobs over stand-in programs: each prints its version and ends with
    /// 2 for the development values, unless the scene breaks one of them.</summary>
    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("good", "", 0)]
    [InlineData("missing", "PRWatch.Worker", 1)]
    [InlineData("version", "PRWatch", 1)]
    [InlineData("version", "PRWatch.Worker", 1)]
    [InlineData("--Port", "PRWatch", 1)]
    [InlineData("--Port", "PRWatch.Worker", 1)]
    [InlineData("--ToolPath", "PRWatch", 1)]
    [InlineData("--ToolPath", "PRWatch.Worker", 1)]
    public void SmokeCheck_ChecksBothPrograms(string broken, string program, int exit)
    {
        foreach (string job in new[] { "macos", "verify" })
        {
            string smoke = RunScript(Step(Job(Workflow(), job), "Smoke check the published app"));
            string temp = Path.Combine(folder, job);
            string publish = Path.Combine(temp, "publish");
            Directory.CreateDirectory(publish);
            foreach (string name in new[] { "PRWatch", "PRWatch.Worker" })
            {
                string scene = name == program ? broken : "";
                if (scene == "missing")
                {
                    continue;
                }

                WriteExecutable(Path.Combine(publish, name), "#!/bin/sh\ncase \"$1\" in\n"
                    + "  version) echo \"" + name + " " + (scene == "version" ? "9.9.9" : "0.1.0") + "\" ;;\n"
                    + "  --Port=*) exit " + (scene == "--Port" ? "0" : "2") + " ;;\n"
                    + "  --ToolPath=*) exit " + (scene == "--ToolPath" ? "0" : "2") + " ;;\n"
                    + "  *) exit 9 ;;\nesac\n");
            }

            Dictionary<string, string> env = new() { ["RELEASE_VERSION"] = "0.1.0", ["RUNNER_TEMP"] = temp };

            (int code, _, string error) = Run(["/bin/bash", "-e", WriteScript(smoke)], "", env, temp);

            Assert.True(exit == 0 ? code == 0 : code != 0, job + " ended with " + code + ": " + error);
            if (exit != 0)
            {
                Assert.Contains(program, error, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void SmokeCheck_GivesEachProgramEachDevelopmentValue()
    {
        foreach (string job in new[] { "macos", "verify" })
        {
            AssertInOrder(Step(Job(Workflow(), job), "Smoke check the published app"),
            [
                "ACTUAL=\"$(\"$RUNNER_TEMP/publish/PRWatch.Worker\" version)\"",
                "if [ \"$ACTUAL\" != \"PRWatch.Worker $RELEASE_VERSION\" ]; then",
                "for PROGRAM in PRWatch PRWatch.Worker; do",
                "for VALUE in \"--Port=8199\" \"--ToolPath=$REFUSED\"; do",
                "\"$RUNNER_TEMP/publish/$PROGRAM\" \"$VALUE\" \"--TokenFile=$REFUSED/PRWatch/access-token\"",
                "if [ \"$CODE\" -ne 2 ]; then",
                "exit 1",
            ]);
        }
    }

    private static void WritePrograms(string publish, params string[] names)
    {
        foreach (string name in names)
        {
            WriteExecutable(Path.Combine(publish, name), "app\n");
        }
    }

    private static void WriteExecutable(string file, string text)
    {
        File.WriteAllText(file, text);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Pack_WithASymlinkedUpdater_Fails()
    {
        string pack = RunScript(Step(Job(Workflow(), "macos"), "Pack"));
        string temp = Path.Combine(folder, "runner");
        string work = Path.Combine(folder, "work");
        Directory.CreateDirectory(Path.Combine(temp, "publish", "wwwroot"));
        File.WriteAllText(Path.Combine(temp, "publish", "wwwroot", "index.html"), "<!doctype html>\n");
        WritePrograms(Path.Combine(temp, "publish"), "PRWatch", "PRWatch.Worker");
        Directory.CreateDirectory(Path.Combine(work, "scripts"));
        string real = Path.Combine(folder, "elsewhere.sh");
        File.WriteAllText(real, "#!/bin/sh\n");
        File.CreateSymbolicLink(Path.Combine(work, "scripts", "updater.sh"), real);
        Dictionary<string, string> env = new() { ["RELEASE_VERSION"] = "0.1.0", ["RUNNER_TEMP"] = temp };

        (int code, _, string error) = Run(["/bin/bash", "-e", WriteScript(pack)], "", env, work);

        Assert.Equal(1, code);
        Assert.Contains("scripts/updater.sh is a symlink", error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(work, "dist", "prwatch-0.1.0-osx-arm64.tar.gz")));
    }

    [Fact]
    public void Release_ChecksThenSumsThenAttestsThenCreates()
    {
        string release = Job(Workflow(), "release");

        Assert.Contains("    runs-on: ubuntu-latest\n", release, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet", release, StringComparison.Ordinal);
        Assert.Contains("      RELEASE_VERSION: ${{ needs.version.outputs.release_version }}\n", release, StringComparison.Ordinal);
        Assert.Contains("      RELEASE_TARGET: ${{ needs.version.outputs.release_target }}\n", release, StringComparison.Ordinal);
        string download = Step(release, "Collect the build artifact");
        Assert.Contains("name: macos-release", download, StringComparison.Ordinal);
        Assert.Contains("path: dist", download, StringComparison.Ordinal);
        Assert.Contains("          TARBALL_SHA256: ${{ needs.macos.outputs.tarball_sha256 }}\n", Step(release, "Check the downloaded files"), StringComparison.Ordinal);
        Assert.Contains("          VERIFIED_SHA256: ${{ needs.verify.outputs.tarball_sha256 }}\n", Step(release, "Check the downloaded files"), StringComparison.Ordinal);
        string container = Step(release, "Collect the container artifact");
        Assert.Contains("name: linux-release", container, StringComparison.Ordinal);
        Assert.Contains("path: dist", container, StringComparison.Ordinal);
        Assert.Contains("          CONTAINER_SHA256: ${{ needs.linux.outputs.container_sha256 }}\n", Step(release, "Check the downloaded files"), StringComparison.Ordinal);
        Assert.Contains("          CONTAINER_VERIFIED_SHA256: ${{ needs.linux-verify.outputs.container_sha256 }}\n", Step(release, "Check the downloaded files"), StringComparison.Ordinal);
        Assert.Contains(
            "shasum -a 256 \"prwatch-$RELEASE_VERSION-osx-arm64.tar.gz\" \"prwatch-$RELEASE_VERSION-linux-arm64.tar.gz\" > SHA256SUMS",
            Step(release, "Checksums"),
            StringComparison.Ordinal);
        Assert.EndsWith(
            "          subject-path: |\n            dist/prwatch-${{ env.RELEASE_VERSION }}-osx-arm64.tar.gz\n" +
                "            dist/prwatch-${{ env.RELEASE_VERSION }}-linux-arm64.tar.gz\n",
            Step(release, "Attest build provenance"),
            StringComparison.Ordinal);
        string create = Step(release, "Create GitHub release");
        Assert.Contains("GH_TOKEN: ${{ github.token }}", create, StringComparison.Ordinal);
        Assert.Contains(
            "gh release create \"v$RELEASE_VERSION\" \"dist/prwatch-$RELEASE_VERSION-osx-arm64.tar.gz\" \"dist/prwatch-$RELEASE_VERSION-linux-arm64.tar.gz\" dist/SHA256SUMS --title \"PRWatch $RELEASE_VERSION\" --generate-notes --target \"$RELEASE_TARGET\" $PRERELEASE\n",
            create,
            StringComparison.Ordinal);
        Assert.Contains("*-*) PRERELEASE=\"--prerelease\" ;;", create, StringComparison.Ordinal);
        Assert.Equal(
            [
                "Collect the build artifact", "Collect the container artifact", "Check the downloaded files", "Checksums",
                "Attest build provenance", "Create GitHub release",
            ],
            StepNames(release));

        // The write-scoped job has no checkout and runs no git; gh names the repository through GH_REPO.
        Assert.DoesNotContain("actions/checkout@", release, StringComparison.Ordinal);
        Assert.DoesNotContain("git ", release, StringComparison.Ordinal);
        Assert.Contains("          GH_REPO: ${{ github.repository }}\n", create, StringComparison.Ordinal);
        Assert.Contains("          GH_TOKEN: ${{ github.token }}\n", create, StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("osx", "good", 0)]
    [InlineData("osx", "extra", 1)]
    [InlineData("osx", "hidden", 1)]
    [InlineData("osx", "symlink", 1)]
    [InlineData("osx", "missing", 1)]
    [InlineData("osx", "upper", 1)]
    [InlineData("osx", "short", 1)]
    [InlineData("osx", "empty", 1)]
    [InlineData("osx", "other", 1)]
    [InlineData("osx", "verified-upper", 1)]
    [InlineData("osx", "verified-short", 1)]
    [InlineData("osx", "verified-empty", 1)]
    [InlineData("osx", "verified-unset", 1)]
    [InlineData("osx", "verified-other", 1)]
    [InlineData("osx", "verified-long", 1)]
    [InlineData("linux", "good", 0)]
    [InlineData("linux", "extra", 1)]
    [InlineData("linux", "hidden", 1)]
    [InlineData("linux", "symlink", 1)]
    [InlineData("linux", "missing", 1)]
    [InlineData("linux", "upper", 1)]
    [InlineData("linux", "short", 1)]
    [InlineData("linux", "empty", 1)]
    [InlineData("linux", "other", 1)]
    [InlineData("linux", "verified-upper", 1)]
    [InlineData("linux", "verified-short", 1)]
    [InlineData("linux", "verified-empty", 1)]
    [InlineData("linux", "verified-unset", 1)]
    [InlineData("linux", "verified-other", 1)]
    [InlineData("linux", "verified-long", 1)]
    public void Release_CheckStep_AcceptsOnlyTheTwoReportedAndVerifiedFiles(string file, string scene, int exit)
    {
        string check = RunScript(Step(Job(Workflow(), "release"), "Check the downloaded files"));
        string dist = Path.Combine(folder, "dist");
        Directory.CreateDirectory(dist);
        string tarball = Path.Combine(dist, "prwatch-0.1.0-" + file + "-arm64.tar.gz");
        string other = Path.Combine(dist, "prwatch-0.1.0-" + (file == "osx" ? "linux" : "osx") + "-arm64.tar.gz");
        byte[] bytes = Encoding.UTF8.GetBytes("tarball bytes");
        byte[] otherBytes = Encoding.UTF8.GetBytes("the other file's bytes");
        string otherHash = Convert.ToHexStringLower(SHA256.HashData(otherBytes));
        File.WriteAllBytes(other, otherBytes);
        string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (scene == "symlink")
        {
            string real = Path.Combine(folder, "real.tar.gz");
            File.WriteAllBytes(real, bytes);
            File.CreateSymbolicLink(tarball, real);
        }
        else if (scene != "missing")
        {
            File.WriteAllBytes(tarball, bytes);
        }

        if (scene == "extra")
        {
            File.WriteAllText(Path.Combine(dist, "SHA256SUMS"), "x\n");
        }
        else if (scene == "hidden")
        {
            File.WriteAllText(Path.Combine(dist, ".extra"), "x\n");
        }

        string reported = scene switch
        {
            "upper" => hash.ToUpperInvariant(),
            "short" => hash[..63],
            "empty" => "",
            "other" => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("other"))),
            _ => hash,
        };
        string verified = scene switch
        {
            "verified-upper" => hash.ToUpperInvariant(),
            "verified-short" => hash[..63],
            "verified-long" => hash + "0",
            "verified-empty" => "",
            "verified-other" => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("other"))),
            _ => hash,
        };
        (string mine, string others) = file == "osx" ? ("", "CONTAINER_") : ("CONTAINER_", "");
        Dictionary<string, string> env = new()
        {
            ["RELEASE_VERSION"] = "0.1.0",
            [mine.Length == 0 ? "TARBALL_SHA256" : "CONTAINER_SHA256"] = reported,
            [others.Length == 0 ? "TARBALL_SHA256" : "CONTAINER_SHA256"] = otherHash,
            [others + "VERIFIED_SHA256"] = otherHash,
        };
        if (scene != "verified-unset")
        {
            env[mine + "VERIFIED_SHA256"] = verified;
        }

        (int code, _, _) = Run(["/bin/bash", "-e", WriteScript(check)], "", env);

        Assert.Equal(exit, code);
    }

    [Fact]
    public void Verify_RepeatsTheMacosBuildStepsByteForByte_ThenChecksHashesAndCompares()
    {
        string workflow = Workflow();
        string macos = Job(workflow, "macos");
        string verify = Job(workflow, "verify");

        Assert.Contains("    runs-on: macos-15\n", verify, StringComparison.Ordinal);
        Assert.Contains("      RELEASE_VERSION: ${{ needs.version.outputs.release_version }}\n", verify, StringComparison.Ordinal);
        foreach (string name in new[]
        {
            "Check out the release commit", "Set up .NET 10", "Restore", "Check the RoomKit package", "Publish",
            "Smoke check the published app", "Pack",
        })
        {
            Assert.Equal(Step(macos, name), Step(verify, name));
        }

        Assert.Contains("persist-credentials: false", Step(verify, "Check out the release commit"), StringComparison.Ordinal);
        Assert.Contains("ref: ${{ needs.version.outputs.release_target }}", Step(verify, "Check out the release commit"), StringComparison.Ordinal);
        Assert.Contains(" -p:ContinuousIntegrationBuild=true ", Step(macos, "Publish"), StringComparison.Ordinal);
        Assert.Contains(" -p:ContinuousIntegrationBuild=true ", Step(verify, "Publish"), StringComparison.Ordinal);

        Assert.Equal(
            [
                "Check out the release commit", "Set up .NET 10", "Restore", "Check the RoomKit package", "Publish",
                "Smoke check the published app", "Pack", "Collect the build artifact", "Check and hash the downloaded tarball",
                "Compare the tarballs", "Verify the downloaded signature",
            ],
            StepNames(verify));
        string download = Step(verify, "Collect the build artifact");
        Assert.Contains("uses: actions/download-artifact@d3f86a106a0bac45b974a628896c90dbdf5c8093 # v4.3.0\n", download, StringComparison.Ordinal);
        Assert.Contains("          name: macos-release\n", download, StringComparison.Ordinal);
        Assert.Contains("          path: downloaded\n", download, StringComparison.Ordinal);
        Assert.Contains("        id: check\n", Step(verify, "Check and hash the downloaded tarball"), StringComparison.Ordinal);
        Assert.Contains("      tarball_sha256: ${{ steps.check.outputs.tarball_sha256 }}\n", verify, StringComparison.Ordinal);
        // The comparison and the signature check are run in ReleaseWorkflowSigningTests.
        Assert.Contains(
            "\n          python3 -I .github/scripts/compare-release.py ${SHA1:+--signed} " +
                "\"dist/prwatch-$RELEASE_VERSION-osx-arm64.tar.gz\" \"downloaded/prwatch-$RELEASE_VERSION-osx-arm64.tar.gz\"\n",
            Step(verify, "Compare the tarballs"),
            StringComparison.Ordinal);

        // Read-only: no upload, no release, no attestation and no token beyond Restore and the RoomKit check.
        Assert.DoesNotContain("upload-artifact", verify, StringComparison.Ordinal);
        Assert.DoesNotContain("attest-build-provenance", verify, StringComparison.Ordinal);
        Assert.DoesNotContain("gh release", verify, StringComparison.Ordinal);
        Assert.Equal(1, Count(verify, "secrets."));
        Assert.Equal(1, Count(verify, "github.token"));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("good", 0)]
    [InlineData("extra", 1)]
    [InlineData("hidden", 1)]
    [InlineData("folder", 1)]
    [InlineData("symlink", 1)]
    [InlineData("missing", 1)]
    [InlineData("tarball-folder", 1)]
    public void Verify_CheckStep_HashesOnlyTheRegularFileTarball(string scene, int exit)
    {
        string check = RunScript(Step(Job(Workflow(), "verify"), "Check and hash the downloaded tarball"));
        string downloaded = Path.Combine(folder, "downloaded");
        Directory.CreateDirectory(downloaded);
        string tarball = Path.Combine(downloaded, "prwatch-0.1.0-osx-arm64.tar.gz");
        byte[] bytes = Encoding.UTF8.GetBytes("tarball bytes");
        string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        switch (scene)
        {
            case "symlink":
                string real = Path.Combine(folder, "real.tar.gz");
                File.WriteAllBytes(real, bytes);
                File.CreateSymbolicLink(tarball, real);
                break;
            case "tarball-folder":
                Directory.CreateDirectory(tarball);
                break;
            case "missing":
                break;
            default:
                File.WriteAllBytes(tarball, bytes);
                break;
        }

        if (scene == "extra")
        {
            File.WriteAllText(Path.Combine(downloaded, "SHA256SUMS"), "x\n");
        }
        else if (scene == "hidden")
        {
            File.WriteAllText(Path.Combine(downloaded, ".extra"), "x\n");
        }
        else if (scene == "folder")
        {
            Directory.CreateDirectory(Path.Combine(downloaded, "sub"));
        }

        string output = Path.Combine(folder, "github-output");
        File.WriteAllText(output, "");
        Dictionary<string, string> env = new() { ["RELEASE_VERSION"] = "0.1.0", ["GITHUB_OUTPUT"] = output };

        (int code, _, _) = Run(["/bin/bash", "-e", WriteScript(check)], "", env);

        Assert.Equal(exit, code);
        Assert.Equal(exit == 0 ? "tarball_sha256=" + hash + "\n" : "", File.ReadAllText(output));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("0.1.0", "v0.1.0|dist/prwatch-0.1.0-osx-arm64.tar.gz|dist/prwatch-0.1.0-linux-arm64.tar.gz|dist/SHA256SUMS|--title|PRWatch 0.1.0|--generate-notes|--target|" + Target + "|")]
    [InlineData("1.2.0-rc.1", "v1.2.0-rc.1|dist/prwatch-1.2.0-rc.1-osx-arm64.tar.gz|dist/prwatch-1.2.0-rc.1-linux-arm64.tar.gz|dist/SHA256SUMS|--title|PRWatch 1.2.0-rc.1|--generate-notes|--target|" + Target + "|--prerelease|")]
    [InlineData("0.2.1", "v0.2.1|dist/prwatch-0.2.1-osx-arm64.tar.gz|dist/prwatch-0.2.1-linux-arm64.tar.gz|dist/SHA256SUMS|--title|PRWatch 0.2.1|--generate-notes|--target|" + Target + "|")]
    [InlineData("0.2.1-develop.7", "v0.2.1-develop.7|dist/prwatch-0.2.1-develop.7-osx-arm64.tar.gz|dist/prwatch-0.2.1-develop.7-linux-arm64.tar.gz|dist/SHA256SUMS|--title|PRWatch 0.2.1-develop.7|--generate-notes|--target|" + Target + "|--prerelease|")]
    public void Release_CreateStep_AddsPrereleaseOnlyForAHyphenVersion(string version, string expected)
    {
        string create = RunScript(Step(Job(Workflow(), "release"), "Create GitHub release"));
        string bin = Path.Combine(folder, "bin");
        Directory.CreateDirectory(bin);
        string log = Path.Combine(folder, "gh-args");
        string gh = Path.Combine(bin, "gh");
        File.WriteAllText(gh, "#!/bin/sh\nshift 2\nfor arg in \"$@\"; do printf '%s|' \"$arg\"; done > \"$GH_LOG\"\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(gh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Dictionary<string, string> env = new()
        {
            ["PATH"] = bin + ":/usr/bin:/bin",
            ["RELEASE_VERSION"] = version,
            ["RELEASE_TARGET"] = Target,
            ["GH_LOG"] = log,
        };

        (int code, _, _) = Run(["/bin/bash", "-e", WriteScript(create)], "", env);

        Assert.Equal(0, code);
        Assert.Equal(expected, File.ReadAllText(log));
    }

    [Fact]
    public void RunBlocks_HoldNoExpressions_AndActionsArePinned()
    {
        string workflow = Workflow();

        List<string> runs = RunBlocks(workflow);
        Assert.Equal(39, runs.Count);
        foreach (string run in runs)
        {
            Assert.DoesNotContain("${{", run, StringComparison.Ordinal);
        }

        string[] uses = [.. workflow.Split('\n')
            .Where(line => line.TrimStart().StartsWith("uses:", StringComparison.Ordinal) ||
                line.TrimStart().StartsWith("- uses:", StringComparison.Ordinal))];
        Assert.Equal(19, uses.Length);
        foreach (string line in uses)
        {
            Assert.Matches(@"uses: [\w.-]+/[\w.-]+@[0-9a-f]{40}( #.*)?$", line);
        }

        foreach (string pin in new[]
        {
            "actions/checkout@11d5960a326750d5838078e36cf38b85af677262 # v4.4.0",
            "actions/setup-dotnet@67a3573c9a986a3f9c594539f4ab511d57bb3ce9 # v4.3.1",
            "actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02 # v4.6.2",
            "actions/download-artifact@d3f86a106a0bac45b974a628896c90dbdf5c8093 # v4.3.0",
            "actions/attest-build-provenance@4d101475d8b20a2381f78447822ac1eab6504dd8 # v4.2.2",
        })
        {
            Assert.Contains(uses, line => line.EndsWith(pin, StringComparison.Ordinal));
        }

        // The job token on the five Restore steps, and the two signing secrets on the Sign step.
        Assert.Equal(7, Count(workflow, "secrets."));
        Assert.Equal(2, Count(Step(Job(workflow, "macos"), "Sign"), "secrets.SIGNING_CERT_"));
        Assert.Equal(5, Count(workflow, "Password=${{ secrets.GITHUB_TOKEN }}\n"));
        Assert.DoesNotContain("pull_request_target", workflow, StringComparison.Ordinal);
        int checkouts = Count(workflow, "uses: actions/checkout@");
        Assert.Equal(7, checkouts);
        Assert.Equal(checkouts, Count(workflow, "persist-credentials: false"));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("push", "refs/heads/develop", Target, Target, 0, "")]
    [InlineData("push", "refs/heads/main", Target, Target, 1, "only for pushes to develop")]
    [InlineData("push", "refs/tags/v0.2.0", Target, Target, 1, "only for pushes to develop")]
    [InlineData("push", "refs/heads/develop", "0123456789ABCDEF0123456789ABCDEF01234567", "0123456789ABCDEF0123456789ABCDEF01234567", 1, "not a lowercase hex")]
    [InlineData("push", "refs/heads/develop", "", "", 1, "not a lowercase hex")]
    [InlineData("push", "refs/heads/develop", "0123456789abcdef", "0123456789abcdef", 1, "not 40 characters")]
    [InlineData("push", "refs/heads/develop", Target, "1123456789abcdef0123456789abcdef01234567", 1, "not the pushed commit")]
    [InlineData("workflow_dispatch", "refs/heads/develop", Target, Target, 1, "Only a push to develop or a merged release")]
    [InlineData("pull_request_target", "refs/heads/develop", Target, Target, 1, "Only a push to develop or a merged release")]
    public void CheckTheEvent_AcceptsOnlyAPushOfTheCheckedOutDevelopCommit(
        string eventName, string gitRef, string sha, string head, int exit, string message)
    {
        // Valid PR fields, so a refusal can only come from the event and push checks.
        Dictionary<string, string> env = EventEnv(head);
        env["GITHUB_EVENT_NAME"] = eventName;
        env["GITHUB_REF"] = gitRef;
        env["GITHUB_SHA"] = sha;

        (int code, _, string error) = RunStep("version", "Check the event", env);

        Assert.Equal(exit, code);
        Assert.Contains(message, error, StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("", "", 0, "")]
    [InlineData("PR_MERGED", "false", 1, "not merged")]
    [InlineData("PR_HEAD_REF", "feature", 1, "must come from develop")]
    [InlineData("PR_HEAD_REPO", "someone/prwatch", 1, "must come from this repository")]
    [InlineData("MERGE_SHA", "xyz", 1, "not a lowercase hex")]
    [InlineData("MERGE_SHA", "0123456789abcdef", 1, "not 40 characters")]
    [InlineData("FAKE_HEAD", "1123456789abcdef0123456789abcdef01234567", 1, "not the merge commit")]
    [InlineData("FAKE_ON_MAIN", "1", 1, "not on main")]
    [InlineData("FAKE_ARCH", "x86_64", 1, "not arm64")]
    public void CheckTheEvent_AcceptsAMergedReleasePr_AndRefusesAnyChange(string name, string value, int exit, string message)
    {
        Dictionary<string, string> env = EventEnv(Target);
        env["GITHUB_EVENT_NAME"] = "pull_request";
        if (name.Length > 0)
        {
            env[name] = value;
        }

        (int code, _, string error) = RunStep("version", "Check the event", env);

        Assert.Equal(exit, code);
        Assert.Contains(message, error, StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("push", "7", "", 0, "RELEASE_VERSION=0.2.1-develop.7\nRELEASE_TARGET=" + Target + "\n")]
    [InlineData("push", "0", "release v0.3.0", 1, "")]
    [InlineData("push", "", "release v0.3.0", 1, "")]
    [InlineData("pull_request", "7", "release v0.3.0", 0, "RELEASE_VERSION=0.3.0\nRELEASE_TARGET=1123456789abcdef0123456789abcdef01234567\n")]
    [InlineData("pull_request", "7", "release v0.2.0", 1, "")]
    public void VersionStep_OutputsTheVersionOfItsEvent_OrNothing(
        string eventName, string runNumber, string title, int exit, string expected)
    {
        string output = Path.Combine(folder, "github-output");
        File.WriteAllText(output, "");
        Dictionary<string, string> env = EventEnv(Target);
        env["GITHUB_EVENT_NAME"] = eventName;
        env["GITHUB_SHA"] = Target;
        env["GITHUB_RUN_NUMBER"] = runNumber;
        env["PR_TITLE"] = title;
        env["MERGE_SHA"] = "1123456789abcdef0123456789abcdef01234567";
        env["GITHUB_OUTPUT"] = output;

        (int code, _, _) = RunStep("version", "Version", env);

        Assert.Equal(exit, code);
        Assert.Equal(expected, File.ReadAllText(output));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("push", "0", "RELEASE_VERSION=0.0.1-develop.7\n")]
    [InlineData("pull_request", "0", "RELEASE_VERSION=0.2.0\n")]
    [InlineData("push", "128", "")]
    [InlineData("pull_request", "128", "")]
    public void VersionStep_WithoutTagsWorks_ButFailsWhenGitFails(string eventName, string gitExit, string version)
    {
        string target = "RELEASE_TARGET=" + Target + "\n";
        foreach (string tags in gitExit == "0" ? new[] { "" } : ["", "v0.1.0\\n"])
        {
            string output = Path.Combine(folder, "github-output");
            File.WriteAllText(output, "");
            Dictionary<string, string> env = EventEnv(Target);
            env["GITHUB_EVENT_NAME"] = eventName;
            env["GITHUB_SHA"] = Target;
            env["GITHUB_RUN_NUMBER"] = "7";
            env["PR_TITLE"] = "release v0.2.0";
            env["GITHUB_OUTPUT"] = output;
            env["FAKE_TAGS"] = tags;
            env["FAKE_TAG_EXIT"] = gitExit;

            (int code, _, string error) = RunStep("version", "Version", env);

            Assert.Equal(gitExit == "0" ? 0 : 1, code);
            Assert.Equal(gitExit == "0" ? version + target : "", File.ReadAllText(output));
            Assert.Equal(gitExit != "0", error.Contains("Could not list the tags", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(DevelopScriptPath, "# Prints the version of a PRWatch develop build")]
    [InlineData(OldPrereleasesPath, "# Prints the PRWatch develop prereleases that a release makes old")]
    public void PrereleaseScripts_AreControlRoomsCopiesWithOnlyTheNameChanged(string path, string header)
    {
        string script = RepoFiles.Read(path);

        Assert.StartsWith("#!/bin/sh\n" + header, script, StringComparison.Ordinal);
        Assert.DoesNotContain("ControlRoom", script, StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("v0.1.0\nv0.2.0\n", "7", "0.2.1-develop.7\n")]
    [InlineData("v0.2.0\nv0.1.0", "7", "0.2.1-develop.7\n")]
    [InlineData("", "7", "0.0.1-develop.7\n")]
    [InlineData("v0.1.0\nv0.9.0-develop.3\n", "7", "0.1.1-develop.7\n")]
    [InlineData("v0.1.0\nv9\nv9.9\nv09.0.0\n9.0.0\nxv9.0.0\nv9.0.0+b\nv9.0.0 \n", "7", "0.1.1-develop.7\n")]
    [InlineData("v0.10.0\nv0.9.0\n", "7", "0.10.1-develop.7\n")]
    [InlineData("v0.9.0\nv0.10.0\n", "12", "0.10.1-develop.12\n")]
    [InlineData("v1.0.9\nv1.0.10\n", "7", "1.0.11-develop.7\n")]
    [InlineData("v9.0.0\nv10.0.0\n", "7", "10.0.1-develop.7\n")]
    public void DevelopVersion_IsThePatchAfterTheHighestRelease(string tags, string runNumber, string stdout)
    {
        (int code, string output, _) = Run(["/bin/sh", RepoFiles.PathOf(DevelopScriptPath), runNumber], tags, []);

        Assert.Equal(0, code);
        Assert.Equal(stdout, output);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("07")]
    [InlineData("x")]
    public void DevelopVersion_RefusesABadRunNumber(string runNumber)
    {
        (int code, string output, _) = Run(["/bin/sh", RepoFiles.PathOf(DevelopScriptPath), runNumber], "", []);

        Assert.Equal(1, code);
        Assert.Equal("", output);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void OldPrereleases_PrintsOnlyDevelopTagsAtOrBelowTheRelease_InInputOrder()
    {
        (int code, string output, _) = Run(["/bin/sh", RepoFiles.PathOf(OldPrereleasesPath), "0.2.1"], PrereleaseTags, []);

        Assert.Equal(0, code);
        Assert.Equal("v0.2.1-develop.7\nv0.1.9-develop.12\nv0.2.0-develop.1\n", output);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("")]
    [InlineData("v0.2.1")]
    [InlineData("0.2")]
    [InlineData("00.2.1")]
    [InlineData("0.2.1-develop.7")]
    [InlineData("0.2.1-rc.1")]
    [InlineData("0.2.1\n0.2.2")]
    public void OldPrereleases_RefusesAnArgumentThatIsNotAPlainVersion(string release)
    {
        (int code, string output, _) = Run(
            ["/bin/sh", RepoFiles.PathOf(OldPrereleasesPath), release], "v0.0.1-develop.1\n", []);

        Assert.Equal(1, code);
        Assert.Equal("", output);
    }

    [Fact]
    public void Prune_IsTheLastJob_ChecksOutTheReleaseCommit_AndHasTheTokenOnlyOnItsStep()
    {
        string prune = Job(Workflow(), "prune");

        Assert.Contains("    needs: [version, release]\n", prune, StringComparison.Ordinal);
        Assert.Contains("    continue-on-error: true\n", prune, StringComparison.Ordinal);
        Assert.Contains("      RELEASE_VERSION: ${{ needs.version.outputs.release_version }}\n", prune, StringComparison.Ordinal);
        Assert.Equal(["Check out the release commit", "Prune old prereleases"], StepNames(prune));
        string checkout = Step(prune, "Check out the release commit");
        Assert.Contains("          ref: ${{ needs.version.outputs.release_target }}\n", checkout, StringComparison.Ordinal);
        Assert.Contains("          persist-credentials: false\n", checkout, StringComparison.Ordinal);
        Assert.Equal(1, Count(prune, "GH_TOKEN"));
        Assert.Equal(1, Count(prune, "github.token"));
        Assert.Contains("          GH_TOKEN: ${{ github.token }}\n", Step(prune, "Prune old prereleases"), StringComparison.Ordinal);
        Assert.DoesNotContain("secrets.", prune, StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("0.2.1", "", 0, "v0.2.1-develop.7 v0.1.9-develop.12 v0.2.0-develop.1")]
    [InlineData("0.2.1", "v0.2.1-develop.7", 0, "v0.2.1-develop.7 v0.1.9-develop.12 v0.2.0-develop.1")]
    [InlineData("0.2.1", "list", 1, "")]
    [InlineData("0.2.1", "list-after-tags", 1, "")]
    [InlineData("0.2.1-develop.7", "", 0, null)]
    [InlineData("1.0.0-rc.1", "", 0, null)]
    public void PruneStep_DeletesExactlyTheOldPrereleases(string version, string fails, int exit, string? deleted)
    {
        string log = Path.Combine(folder, "gh-args");
        string tags = Path.Combine(folder, "gh-tags");
        File.WriteAllText(log, "");
        File.WriteAllText(tags, PrereleaseTags);
        WriteProgram(
            "gh",
            "for arg in \"$@\"; do printf '%s|' \"$arg\"; done >> \"$GH_LOG\"\necho >> \"$GH_LOG\"\n" +
            "if [ \"$2\" = list ]; then\n  [ \"$GH_FAILS\" != list ] || exit 1\n  cat \"$GH_TAGS\"\n  [ \"$GH_FAILS\" != list-after-tags ] || exit 1\nelse\n  [ \"$3\" != \"$GH_FAILS\" ] || exit 1\nfi\n");
        Dictionary<string, string> env = new()
        {
            ["RELEASE_VERSION"] = version,
            ["GH_LOG"] = log,
            ["GH_TAGS"] = tags,
            ["GH_FAILS"] = fails,
        };

        (int code, string output, _) = RunStep("prune", "Prune old prereleases", env);

        Assert.Equal(exit, code);
        string list = "release|list|--limit|1000|--json|tagName,isPrerelease|--jq|.[] | select(.isPrerelease) | .tagName|\n";
        IEnumerable<string> deletes = (deleted ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(tag => "release|delete|" + tag + "|--cleanup-tag|--yes|\n");
        Assert.Equal(deleted is null ? "" : list + string.Concat(deletes), File.ReadAllText(log));
        bool warned = output.Contains("::warning::Could not delete prerelease v0.2.1-develop.7", StringComparison.Ordinal);
        Assert.Equal(fails == "v0.2.1-develop.7", warned);
    }

    [Fact]
    public void Jobs_AfterVersionHaveNoIf_SoAFailedTestPublishesNothing()
    {
        string workflow = Workflow();
        string[] jobs = ["macos-tests", "macos", "verify", "linux", "linux-verify", "release", "prune"];

        // The one step that runs after a failed one only removes the signing keychain; it can't make the job pass.
        const string Remove = "      - name: Remove signing keychain\n        if: always()\n";
        Assert.Equal(1, Count(Job(workflow, "macos"), Remove));
        foreach (string job in jobs)
        {
            Assert.DoesNotMatch(@"(?m)^\s+(- )?if:", Job(workflow, job).Replace(Remove, "", StringComparison.Ordinal));
        }

        foreach (string job in jobs.Take(6))
        {
            Assert.DoesNotContain("continue-on-error", Job(workflow, job), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Updater_OnTheStableChannel_NeverTakesAPrerelease()
    {
        string updater = RepoFiles.Read("scripts/updater.sh");

        string latest = updater[updater.IndexOf("\nlatest_tag() {\n", StringComparison.Ordinal)..];
        latest = latest[..latest.IndexOf("\n}\n", StringComparison.Ordinal)];
        Assert.Contains("\"$RELEASES/latest\" && printf x", latest, StringComparison.Ordinal);
        string choice =
            "if [ \"$CHANNEL\" = develop ]; then\n    develop_tag\nelse\n    latest_tag\n    case $TAG in\n" +
            "        *-*) finish current ;;\n    esac\nfi\n";
        int choiceAt = updater.IndexOf(choice, StringComparison.Ordinal);
        int downloadAt = updater.IndexOf("\ndownload \"", StringComparison.Ordinal);
        Assert.True(choiceAt > 0 && downloadAt > choiceAt);
    }

    [Fact]
    public void Docs_NameThePrereleasesAndTheirRules()
    {
        string header = Workflow().Split("\nname: Release\n")[0];
        Assert.DoesNotContain("stable-only", header, StringComparison.Ordinal);
        Assert.DoesNotContain("Only this job has write permissions", header, StringComparison.Ordinal);
        Assert.Contains("-develop.<run number>", header, StringComparison.Ordinal);
        foreach (string file in new[] { "CLAUDE.md", "README.md" })
        {
            string text = RepoFiles.Read(file).Replace("\n", " ", StringComparison.Ordinal);
            foreach (string part in new[] { "vX.Y.Z-develop.", "only `backlog.md`", "prune", "stable update channel ignores prereleases" })
            {
                Assert.Contains(part, file == "README.md" ? text.Replace("pruning", "prune", StringComparison.Ordinal) : text, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>For the release 0.2.1: three old develop prereleases, and tags that must all stay.</summary>
    private const string PrereleaseTags =
        "v0.2.1-develop.7\nv0.2.1\nv0.2.1-rc.1\nv0.2.2-develop.1\nv0.1.9-develop.12\nv0.10.0-develop.1\nv1.0.0-develop.1\n" +
        "v0.2.0-develop.1\nv0.1.0-develop.0\nv0.1.0-develop.01\nv0.1.0-develop.1x\nv0.1.0-develop\n0.1.0-develop.1\n" +
        "v0.1-develop.1\nv0.1.0-develop.1; echo v0.1.0-develop.2\n";

    /// <summary>The environment of a version-job step: a valid merged release PR, with a fake git and uname.</summary>
    private Dictionary<string, string> EventEnv(string head)
    {
        WriteProgram("uname", "printf '%s\\n' \"$FAKE_ARCH\"\n");
        WriteProgram(
            "git",
            "case \"$*\" in\n" +
            "  'rev-parse HEAD') printf '%s\\n' \"$FAKE_HEAD\" ;;\n" +
            "  'merge-base --is-ancestor '*' origin/main') exit \"$FAKE_ON_MAIN\" ;;\n" +
            "  'tag --list v*') printf \"$FAKE_TAGS\"; exit \"$FAKE_TAG_EXIT\" ;;\n" +
            "  *) exit 2 ;;\nesac\n");
        return new Dictionary<string, string>
        {
            ["FAKE_ARCH"] = "arm64",
            ["FAKE_HEAD"] = head,
            ["FAKE_ON_MAIN"] = "0",
            ["FAKE_TAGS"] = "v0.1.0\\nv0.2.0\\n",
            ["FAKE_TAG_EXIT"] = "0",
            ["GITHUB_REPOSITORY"] = "nothisisnotdaniel/prwatch",
            ["PR_MERGED"] = "true",
            ["PR_HEAD_REF"] = "develop",
            ["PR_HEAD_REPO"] = "nothisisnotdaniel/prwatch",
            ["MERGE_SHA"] = Target,
        };
    }

    /// <summary>Writes a fake program into the test's own <c>bin</c> folder, which <see cref="RunStep"/> puts first.</summary>
    private void WriteProgram(string name, string body)
    {
        string bin = Path.Combine(folder, "bin");
        Directory.CreateDirectory(bin);
        string path = Path.Combine(bin, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Runs one step's script as the runner does, with the fakes first on the PATH and copies of the
    /// repository's scripts in a work folder of the test.</summary>
    private (int Code, string Stdout, string Stderr) RunStep(string job, string step, Dictionary<string, string> env)
    {
        string work = Path.Combine(folder, "checkout");
        string scripts = Path.Combine(work, ".github", "scripts");
        Directory.CreateDirectory(scripts);
        foreach (string path in new[]
        {
            ScriptPath, DevelopScriptPath, OldPrereleasesPath, SigningCertPath, SigningKeychainPath, VerifySignaturePath,
        })
        {
            File.WriteAllText(Path.Combine(scripts, Path.GetFileName(path)), RepoFiles.Read(path));
        }

        env["PATH"] = Path.Combine(folder, "bin") + ":/usr/bin:/bin";
        return Run(["/bin/bash", "-e", WriteScript(RunScript(Step(Job(Workflow(), job), step)))], "", env, work);
    }

    private static string Workflow()
    {
        return RepoFiles.Read(WorkflowPath);
    }

    internal static List<string> JobNames(string workflow)
    {
        string jobs = workflow[(workflow.IndexOf("\njobs:\n", StringComparison.Ordinal) + 7)..];
        return [.. jobs.Split('\n')
            .Where(line => line.Length > 2 && line.StartsWith("  ", StringComparison.Ordinal) && line[2] != ' ' && line[2] != '#')
            .Select(line => line.Trim().TrimEnd(':'))];
    }

    /// <summary>The lines of one job: from <c>  name:</c> to the next line indented two spaces.</summary>
    internal static string Job(string workflow, string name)
    {
        string jobs = workflow[(workflow.IndexOf("\njobs:\n", StringComparison.Ordinal) + 7)..];
        string[] lines = jobs.Split('\n');
        int start = Array.IndexOf(lines, "  " + name + ":");
        Assert.True(start >= 0, name);
        int end = start + 1;
        while (end < lines.Length && !(lines[end].Length > 2 && lines[end].StartsWith("  ", StringComparison.Ordinal) && lines[end][2] != ' '))
        {
            end++;
        }

        return string.Join('\n', lines[start..end]) + "\n";
    }

    private static List<string> Permissions(string job)
    {
        string[] lines = job.Split('\n');
        int start = Array.IndexOf(lines, "    permissions:");
        Assert.True(start >= 0);
        return [.. lines.Skip(start + 1).TakeWhile(line => line.StartsWith("      ", StringComparison.Ordinal)).Select(line => line.Trim())];
    }

    internal static List<string> StepNames(string job)
    {
        return [.. job.Split('\n')
            .Where(line => line.StartsWith("      - name: ", StringComparison.Ordinal))
            .Select(line => line["      - name: ".Length..])];
    }

    /// <summary>One step: from its <c>- name:</c> line to the next step, without trailing blank lines.</summary>
    internal static string Step(string text, string name)
    {
        string[] lines = text.Split('\n');
        int start = Array.IndexOf(lines, "      - name: " + name);
        Assert.True(start >= 0, name);
        int end = start + 1;
        while (end < lines.Length && !lines[end].StartsWith("      - name: ", StringComparison.Ordinal) &&
            !lines[end].StartsWith("      # ", StringComparison.Ordinal) &&
            !(lines[end].Length > 2 && lines[end].StartsWith("  ", StringComparison.Ordinal) && lines[end][2] != ' '))
        {
            end++;
        }

        while (end > start && lines[end - 1].Trim().Length == 0)
        {
            end--;
        }

        return string.Join('\n', lines[start..end]) + "\n";
    }

    /// <summary>Every <c>run:</c> block: <c>run: &lt;command&gt;</c>, or <c>run: |</c> with the lines indented under it.</summary>
    private static List<string> RunBlocks(string text)
    {
        string[] lines = text.Split('\n');
        List<string> blocks = [];
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (!trimmed.StartsWith("run:", StringComparison.Ordinal))
            {
                continue;
            }

            int indent = lines[i].Length - trimmed.Length;
            StringBuilder block = new(trimmed);
            if (trimmed == "run: |")
            {
                int j = i + 1;
                while (j < lines.Length && (lines[j].Trim().Length == 0 || lines[j].Length - lines[j].TrimStart().Length > indent))
                {
                    block.Append('\n').Append(lines[j]);
                    j++;
                }
            }

            blocks.Add(block.ToString());
        }

        return blocks;
    }

    /// <summary>The script of a step: its one-line <c>run:</c>, or its <c>run: |</c> block with the common indent
    /// removed.</summary>
    internal static string RunScript(string step)
    {
        string block = RunBlocks(step).Single();
        if (!block.Contains('\n'))
        {
            return block["run: ".Length..] + "\n";
        }

        Assert.StartsWith("run: |\n", block, StringComparison.Ordinal);
        string[] lines = block.Split('\n')[1..];
        int indent = lines.Where(line => line.Trim().Length > 0).Min(line => line.Length - line.TrimStart().Length);
        return string.Join('\n', lines.Select(line => line.Length >= indent ? line[indent..] : "")).TrimEnd() + "\n";
    }

    private static int Count(string text, string part)
    {
        int count = 0;
        int at = text.IndexOf(part, StringComparison.Ordinal);
        while (at >= 0)
        {
            count++;
            at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal);
        }

        return count;
    }

    private static void AssertInOrder(string text, string[] parts)
    {
        int last = -1;
        foreach (string part in parts)
        {
            int at = text.IndexOf(part, last + 1, StringComparison.Ordinal);
            Assert.True(at > last, part);
            last = at;
        }
    }

    private string WriteScript(string script)
    {
        string path = Path.Combine(folder, "step-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(path, script);
        return path;
    }

    private (int Code, string Stdout, string Stderr) Run(string[] argv, string stdin, Dictionary<string, string> env,
        string? cwd = null, TimeSpan? limit = null)
    {
        ProcessStartInfo start = new(argv[0])
        {
            WorkingDirectory = cwd ?? folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in argv[1..])
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        foreach (KeyValuePair<string, string> pair in env)
        {
            start.Environment[pair.Key] = pair.Value;
        }

        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        try
        {
            process.StandardInput.Write(stdin);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // A script that refuses its argument exits without reading stdin.
        }

        TimeSpan bound = limit ?? ProcessLimit;
        if (!process.WaitForExit(bound))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail(argv[0] + " did not exit within " + bound.TotalSeconds + " s");
        }

        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
