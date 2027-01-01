using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace PRWatch.Tests;

/// <summary>Runs CI's "Check the RoomKit package" step with <c>/bin/bash -e</c> in its own temp folder, which holds a
/// copy of the real <c>check-roomkit.sh</c>, with a fake <c>gh</c> (no network) and only <c>PATH</c>, <c>HOME</c>, <c>NUGET_PACKAGES</c> and <c>GH_TOKEN</c> in its
/// environment, plus the step's jq filter run by the real <c>/usr/bin/jq</c> on a recorded <c>gh</c> result.</summary>
/// <remarks>These tests need <c>/bin/bash</c>, <c>/usr/bin/jq</c> and Unix file modes (fake executables), so they do
/// not run on Windows. Releases and two of CI's jobs run this step on macOS and Linux; CI's Windows job runs the same script
/// with <c>sha256sum</c>, for which a fake stands in here. Only the <c>File.SetUnixFileMode</c> calls are guarded by
/// <c>OperatingSystem.IsWindows()</c>, so <c>/bin/bash</c> is still required.</remarks>
public sealed class RoomKitCheckStepTests : IDisposable
{
    private const string Version = "1.2.3";
    private const string Package = "RoomKit." + Version + ".nupkg";
    private const string Jq = "/usr/bin/jq";

    private const string Filter =
        "length > 0 and all(.[]; .verificationResult.signature.certificate | " +
        ".githubWorkflowTrigger == \"pull_request\" and .sourceRepositoryRef == \"refs/heads/main\" and " +
        ".runnerEnvironment == \"github-hosted\")";

    private const string RealResult = "tests/PRWatch.Tests/Fixtures/roomkit-0.1.0-attestation.json";
    private const string EndOfCall = "--end-of-call--";
    private static readonly TimeSpan ProcessLimit = TimeSpan.FromSeconds(10);
    private static readonly byte[] PackageBytes = Encoding.UTF8.GetBytes("fake RoomKit package bytes");
    private static readonly string PackageHash = Convert.ToHexStringLower(SHA256.HashData(PackageBytes));
    private static readonly string OtherHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("other")));

    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-check-").FullName;
    private readonly string work;
    private readonly string packages;
    private readonly string home;
    private readonly string calls;
    private readonly string ghExit;
    private readonly string ghOutput;
    private readonly string hashCalls;
    private readonly string bin;

    public RoomKitCheckStepTests()
    {
        work = Path.Combine(folder, "work");
        packages = Path.Combine(folder, "packages");
        home = Path.Combine(folder, "home");
        calls = Path.Combine(folder, "gh-calls");
        ghExit = Path.Combine(folder, "gh-exit");
        ghOutput = Path.Combine(folder, "gh-output");
        Directory.CreateDirectory(Path.Combine(work, "src", "PRWatch"));
        Directory.CreateDirectory(home);
        File.WriteAllText(
            Path.Combine(work, "src", "PRWatch", "PRWatch.csproj"),
            "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"RoomKit\" Version=\"[" + Version + "]\" />\n  </ItemGroup>\n</Project>\n");
        WritePackage(packages);
        File.WriteAllText(ghExit, "0\n");
        File.WriteAllText(ghOutput, "true\n");
        hashCalls = Path.Combine(folder, "hash-calls");
        bin = Path.Combine(folder, "fakebin");
        Directory.CreateDirectory(bin);
        string script = Path.Combine(work, ReleaseWorkflowTests.RoomKitScript);
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.Copy(RepoFiles.PathOf(ReleaseWorkflowTests.RoomKitScript), script);
        WriteFakeGh();
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void AllChecksPass_CallsGhOnceWithTheExactArguments()
    {
        WritePin(PackageHash + "  " + Package + "\n");

        (int code, _, string stderr) = RunStep();

        Assert.True(code == 0, stderr);
        List<string[]> log = Calls();
        string[] argv = Assert.Single(log);
        Assert.Equal(
            [
                "attestation", "verify", PackagePath(packages),
                "--repo", "nothisisnotdaniel/roomkit",
                "--cert-identity", "https://github.com/nothisisnotdaniel/roomkit/.github/workflows/release.yml@refs/heads/main",
                "--cert-oidc-issuer", "https://token.actions.githubusercontent.com",
                "--source-ref", "refs/heads/main",
                "--deny-self-hosted-runners",
                "--format", "json",
                "--jq", Filter,
            ],
            argv);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void WithoutNugetPackages_HashesTheFileUnderHome()
    {
        WritePin(PackageHash + "  " + Package + "\n");
        string fallback = Path.Combine(home, ".nuget", "packages");
        WritePackage(fallback);

        (int code, _, string stderr) = RunStep(withNugetPackages: false);

        Assert.True(code == 0, stderr);
        Assert.Equal(PackagePath(fallback), Assert.Single(Calls())[2]);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void PinMismatch_FailsWithoutCallingGh()
    {
        WritePin(OtherHash + "  " + Package + "\n");

        (int code, _, string stderr) = RunStep();

        Assert.NotEqual(0, code);
        Assert.Contains(Package + " does not match roomkit.sha256.", stderr, StringComparison.Ordinal);
        Assert.Empty(Calls());
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("other-version")]
    [InlineData("two-lines")]
    [InlineData("upper-case")]
    public void PinMissingEmptyOrForAnotherVersion_FailsWithoutCallingGh(string scene)
    {
        string? pin = scene switch
        {
            "missing" => null,
            "empty" => "",
            "other-version" => PackageHash + "  RoomKit.1.2.4.nupkg\n",
            "two-lines" => PackageHash + "  " + Package + "\n" + PackageHash + "  " + Package + "\n",
            _ => PackageHash.ToUpperInvariant() + "  " + Package + "\n",
        };
        if (pin is not null)
        {
            WritePin(pin);
        }

        (int code, _, string stderr) = RunStep();

        Assert.NotEqual(0, code);
        Assert.Contains(Package + " does not match roomkit.sha256.", stderr, StringComparison.Ordinal);
        Assert.Empty(Calls());
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void MissingVersion_FailsWithTheCurrentMessage()
    {
        WritePin(PackageHash + "  " + Package + "\n");
        File.WriteAllText(Path.Combine(work, "src", "PRWatch", "PRWatch.csproj"), "<Project />\n");

        (int code, _, string stderr) = RunStep();

        Assert.NotEqual(0, code);
        Assert.Contains("No pinned RoomKit version in src/PRWatch/PRWatch.csproj.", stderr, StringComparison.Ordinal);
        Assert.Empty(Calls());
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void PackageFileMissing_FailsWithoutCallingGh()
    {
        WritePin(PackageHash + "  " + Package + "\n");
        File.Delete(PackagePath(packages));

        (int code, _, string stderr) = RunStep();

        Assert.NotEqual(0, code);
        Assert.Contains(Package + " is not in the restored packages.", stderr, StringComparison.Ordinal);
        Assert.Empty(Calls());
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void PackageFileIsALink_FailsWithoutCallingGh()
    {
        WritePin(PackageHash + "  " + Package + "\n");
        string target = Path.Combine(folder, "elsewhere.nupkg");
        File.Move(PackagePath(packages), target);
        File.CreateSymbolicLink(PackagePath(packages), target);

        (int code, _, string stderr) = RunStep();

        Assert.NotEqual(0, code);
        Assert.Contains(Package + " is not in the restored packages.", stderr, StringComparison.Ordinal);
        Assert.Empty(Calls());
    }

    /// <summary>The Windows job's step, with a fake <c>sha256sum</c>, because a Mac may have none on this <c>PATH</c>.</summary>
    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData(true)]
    [InlineData(false)]
    public void WindowsStep_HashesWithSha256sum_AndComparesThePin(bool rightPin)
    {
        WritePin((rightPin ? PackageHash : OtherHash) + "  " + Package + "\n");
        WriteHashProgram("sha256sum", "exec /usr/bin/shasum -a 256 \"$@\"");
        WriteHashProgram("shasum", "exit 1");

        (int code, _, string stderr) = RunStep(job: "test-windows");

        Assert.Equal(["sha256sum"], HashCalls());
        if (rightPin)
        {
            Assert.True(code == 0, stderr);
            Assert.Equal(PackagePath(packages), Assert.Single(Calls())[2]);
        }
        else
        {
            Assert.Equal(1, code);
            Assert.Contains(Package + " does not match roomkit.sha256.", stderr, StringComparison.Ordinal);
            Assert.Empty(Calls());
        }
    }

    /// <summary>The other hash program would give the right hash, so a script that falls back to it passes here.</summary>
    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("test", "shasum", "missing")]
    [InlineData("test", "shasum", "no-hash")]
    [InlineData("test-windows", "sha256sum", "missing")]
    [InlineData("test-windows", "sha256sum", "no-hash")]
    [InlineData("test-windows", "sha256sum", "after-the-hash")]
    public void HashProgramMissingOrFailing_FailsWithoutCallingGhOrTheOtherProgram(string job, string program, string scene)
    {
        WritePin(PackageHash + "  " + Package + "\n");
        WriteHashProgram(program == "shasum" ? "sha256sum" : "shasum", "echo '" + PackageHash + "  package'");
        if (scene != "missing")
        {
            WriteHashProgram(program, (scene == "no-hash" ? "" : "echo '" + PackageHash + "  package'\n") + "exit 3");
        }

        (int code, _, string stderr) = RunStep(job: job, path: PathWithoutHashPrograms());

        Assert.NotEqual(0, code);
        if (scene == "missing")
        {
            Assert.Contains(program + ": command not found", stderr, StringComparison.Ordinal);
        }

        Assert.Equal(scene == "missing" ? [] : [program], HashCalls());
        Assert.Empty(Calls());
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("")]
    [InlineData(" ''")]
    [InlineData(" md5")]
    [InlineData(" shasum sha256sum")]
    [InlineData(" shasum ''")]
    public void MissingUnknownOrSecondArgument_ExitsWith2BeforeAnyCheck(string arguments)
    {
        WritePin(PackageHash + "  " + Package + "\n");
        WriteHashProgram("shasum", "echo '" + PackageHash + "  package'");
        WriteHashProgram("sha256sum", "echo '" + PackageHash + "  package'");

        (int code, _, string stderr) = RunStep(arguments: arguments);

        Assert.Equal(2, code);
        Assert.Equal("usage: check-roomkit.sh shasum|sha256sum\n", stderr);
        Assert.Empty(HashCalls());
        Assert.Empty(Calls());
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData(1, "true\n")]
    [InlineData(0, "false\n")]
    [InlineData(0, "")]
    public void AttestationFailsOrIsNotExactlyTrue_Fails(int exit, string output)
    {
        WritePin(PackageHash + "  " + Package + "\n");
        File.WriteAllText(ghExit, exit + "\n");
        File.WriteAllText(ghOutput, output);

        (int code, _, string stderr) = RunStep();

        Assert.NotEqual(0, code);
        Assert.Contains(Package + " has no valid roomkit release attestation.", stderr, StringComparison.Ordinal);
        Assert.Single(Calls());
    }

    [JqTheory]
    [InlineData("real", "true")]
    [InlineData("push", "false")]
    [InlineData("none", "false")]
    public void Filter_IsTrueOnlyForAMergedPrRunOnMain(string scene, string expected)
    {
        WritePin(PackageHash + "  " + Package + "\n");
        Assert.Equal(0, RunStep().Code);
        string filter = Assert.Single(Calls())[^1];
        Assert.Equal(Filter, filter);
        string real = RepoFiles.Read(RealResult);
        Assert.Contains("\"githubWorkflowTrigger\":\"pull_request\"", real, StringComparison.Ordinal);
        string input = scene switch
        {
            "real" => real,
            "push" => real.Replace("\"githubWorkflowTrigger\":\"pull_request\"", "\"githubWorkflowTrigger\":\"push\"", StringComparison.Ordinal),
            _ => "[]\n",
        };

        (int code, string stdout, string stderr) = Run(Jq, [filter], input);

        Assert.True(code == 0, stderr);
        Assert.Equal(expected + "\n", stdout);
    }

    /// <summary>A theory that is skipped, with the reason, where <c>/usr/bin/jq</c> is not installed.</summary>
    private sealed class JqTheoryAttribute : TheoryAttribute
    {
        public JqTheoryAttribute()
        {
            if (!File.Exists(Jq))
            {
                Skip = Jq + " is not installed, so the step's jq filter cannot be run here.";
            }
        }
    }

    private static string PackagePath(string root)
    {
        return Path.Combine(root, "roomkit", Version, "roomkit." + Version + ".nupkg");
    }

    private static void WritePackage(string root)
    {
        string path = PackagePath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, PackageBytes);
    }

    private void WritePin(string text)
    {
        File.WriteAllText(Path.Combine(work, "roomkit.sha256"), text);
    }

    /// <summary>Every <c>gh</c> call, one argv each.</summary>
    private List<string[]> Calls()
    {
        List<string[]> result = [];
        if (!File.Exists(calls))
        {
            return result;
        }

        List<string> current = [];
        foreach (string line in File.ReadAllLines(calls))
        {
            if (line == EndOfCall)
            {
                result.Add([.. current]);
                current.Clear();
            }
            else
            {
                current.Add(line);
            }
        }

        return result;
    }

    private void WriteFakeGh()
    {
        WriteProgram(
            "gh",
            "#!/bin/sh\n" +
            "printf '%s\\n' \"$@\" '" + EndOfCall + "' >> '" + calls + "'\n" +
            "cat '" + ghOutput + "'\n" +
            "exit \"$(cat '" + ghExit + "')\"\n");
    }

    /// <summary>A fake hash program that logs its name, then runs <paramref name="body"/>.</summary>
    private void WriteHashProgram(string name, string body)
    {
        WriteProgram(name, "#!/bin/sh\necho " + name + " >> '" + hashCalls + "'\n" + body + "\n");
    }

    private string[] HashCalls()
    {
        return File.Exists(hashCalls) ? File.ReadAllLines(hashCalls) : [];
    }

    /// <summary>A <c>PATH</c> with the fakes and only the other programs that the step needs, so a hash program without
    /// a fake is missing, whatever this machine has.</summary>
    private string PathWithoutHashPrograms()
    {
        string tools = Path.Combine(folder, "tools");
        Directory.CreateDirectory(tools);
        foreach (string tool in new[] { "/bin/bash", "/bin/cat", "/usr/bin/awk", "/usr/bin/sed" })
        {
            File.CreateSymbolicLink(Path.Combine(tools, Path.GetFileName(tool)), tool);
        }

        return bin + ":" + tools;
    }

    private void WriteProgram(string name, string text)
    {
        string path = Path.Combine(bin, name);
        File.WriteAllText(path, text);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private (int Code, string Stdout, string Stderr) RunStep(
        bool withNugetPackages = true, string job = "test", string? path = null, string? arguments = null)
    {
        string step = ReleaseWorkflowTests.RunScript(ReleaseWorkflowTests.Step(
            ReleaseWorkflowTests.Job(RepoFiles.Read(".github/workflows/ci.yml"), job), "Check the RoomKit package"));
        if (arguments is not null)
        {
            Assert.EndsWith(" shasum\n", step, StringComparison.Ordinal);
            step = step[..^" shasum\n".Length] + arguments + "\n";
        }

        string script = Path.Combine(folder, "step.sh");
        File.WriteAllText(script, step);
        Dictionary<string, string> env = new()
        {
            ["PATH"] = path ?? bin + ":/usr/bin:/bin",
            ["HOME"] = home,
            ["GH_TOKEN"] = "x",
        };
        if (withNugetPackages)
        {
            env["NUGET_PACKAGES"] = packages;
        }

        return Run("/bin/bash", ["-e", script], "", env);
    }

    private (int Code, string Stdout, string Stderr) Run(
        string program, string[] args, string stdin, Dictionary<string, string>? env = null)
    {
        ProcessStartInfo start = new(program)
        {
            WorkingDirectory = work,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        foreach (KeyValuePair<string, string> pair in env ?? [])
        {
            start.Environment[pair.Key] = pair.Value;
        }

        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(stdin);
        process.StandardInput.Close();
        if (!process.WaitForExit(ProcessLimit))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail(program + " did not exit within " + ProcessLimit.TotalSeconds + " s");
        }

        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
