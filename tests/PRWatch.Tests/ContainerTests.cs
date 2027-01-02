using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PRWatch.Tests;

/// <summary>The Linux container of the page (job 1143): its Dockerfile, the update of its base, and the steps of the
/// release's <c>linux</c> and <c>linux-verify</c> jobs, run as the runner does in a copy of the scripts with a stand-in
/// <c>docker</c>, <c>curl</c>, <c>sudo</c>, <c>uname</c> and <c>sleep</c>. The images are small hand-made files. Only
/// CI's <c>container</c> job and a release build and start a real one.</summary>
public sealed class ContainerTests : IDisposable
{
    private const string Version = "0.2.1-develop.7";
    private const string Image = "localhost/prwatch:" + Version;
    private const string FileName = "prwatch-" + Version + "-linux-arm64.tar.gz";
    private const string Host = "prwatch.example.ts.net";
    private const string Health = "{\"version\":\"" + Version + "\"}";
    private const UnixFileMode Plain =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode Exec =
        Plain | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private static readonly TimeSpan ProcessLimit = TimeSpan.FromSeconds(60);
    private static readonly byte[] BaseOne = Encoding.UTF8.GetBytes("first base layer");
    private static readonly byte[] BaseTwo = Encoding.UTF8.GetBytes("second base layer");

    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-container-").FullName;

    private string Checkout => Path.Combine(folder, "checkout");

    private string Bin => Path.Combine(folder, "bin");

    private string Log => Path.Combine(folder, "docker-calls");

    private string Publish => Path.Combine(folder, "runner", "publish");

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void Dockerfile_HasOnePinnedBase_NoHost_AndRunsAsAnOrdinaryUser()
    {
        string[] lines = [.. RepoFiles.Read("container/Dockerfile").TrimEnd().Split('\n').Where(line => !line.StartsWith('#'))];

        string from = Assert.Single(lines, line => line.StartsWith("FROM", StringComparison.OrdinalIgnoreCase));
        Assert.Matches(@"^FROM mcr\.microsoft\.com/dotnet/aspnet:10\.0\.\d+-noble@sha256:[0-9a-f]{64}$", from);
        Assert.DoesNotContain("alpine", from, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            [
                from,
                "ENV DOTNET_EnableDiagnostics=0",
                "COPY . /app",
                "USER 1654:1654",
                "ENTRYPOINT [\"/app/PRWatch\", \"--RemoteWorkers\", \"true\", \"--TokenFile\", \"/data/access-token\"]",
            ],
            lines);
    }

    [Fact]
    public void Dependabot_UpdatesOnlyTheBase_OnceAMonth_IntoDevelop()
    {
        string[] lines = [.. RepoFiles.Read(".github/dependabot.yml").TrimEnd().Split('\n').Where(line => !line.StartsWith('#'))];

        Assert.Equal(
            [
                "version: 2",
                "updates:",
                "  - package-ecosystem: \"docker\"",
                "    directory: \"/container\"",
                "    target-branch: \"develop\"",
                "    schedule:",
                "      interval: \"monthly\"",
                "    open-pull-requests-limit: 1",
                "    ignore:",
                "      - dependency-name: \"*\"",
                "        update-types:",
                "          - \"version-update:semver-major\"",
            ],
            lines);
        Assert.True(File.Exists(RepoFiles.PathOf("container/Dockerfile")));
    }

    /// <summary>The worker is left out only with <c>PageOnly=true</c>, so the Mac's publish, which never sets it, still
    /// holds both programs.</summary>
    [Fact]
    public void Csproj_LeavesTheWorkerOutOnlyForPageOnly_WhichTheMacNeverSets()
    {
        XElement worker = Assert.Single(
            XDocument.Parse(RepoFiles.Read("src/PRWatch/PRWatch.csproj")).Descendants("ProjectReference"),
            reference => ((string)reference.Attribute("Include")!).Contains("PRWatch.Worker", StringComparison.Ordinal));
        Assert.Equal("'$(PageOnly)' != 'true'", (string?)worker.Attribute("Condition"));

        string workflow = Workflow();
        foreach (string job in new[] { "macos-tests", "macos", "verify" })
        {
            Assert.DoesNotContain("PageOnly", ReleaseWorkflowTests.Job(workflow, job), StringComparison.Ordinal);
        }

        foreach (string job in new[] { "linux", "linux-verify" })
        {
            Assert.EndsWith(
                "run: dotnet publish src/PRWatch -c Release -r linux-arm64 --no-self-contained --no-restore -p:PageOnly=true " +
                    "-p:Version=\"$RELEASE_VERSION\" -p:ContinuousIntegrationBuild=true -o \"$RUNNER_TEMP/publish\"\n",
                ReleaseWorkflowTests.Step(ReleaseWorkflowTests.Job(workflow, job), "Publish"),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LinuxVerify_RepeatsTheBuild_ComparesThenStarts_WithNoOtherToken()
    {
        string workflow = Workflow();
        string linux = ReleaseWorkflowTests.Job(workflow, "linux");
        string verify = ReleaseWorkflowTests.Job(workflow, "linux-verify");
        string[] build =
        [
            "Check out the release commit", "Set up .NET 10", "Restore", "Check the RoomKit package", "Publish",
            "Build the container",
        ];

        Assert.Equal([.. build, "Hash the container file", "Save the container file"], ReleaseWorkflowTests.StepNames(linux));
        Assert.Equal(
            [
                .. build, "Collect the build artifact", "Check and hash the downloaded container file",
                "Compare the containers", "Start the downloaded container",
            ],
            ReleaseWorkflowTests.StepNames(verify));
        foreach (string step in build)
        {
            Assert.Equal(ReleaseWorkflowTests.Step(linux, step), ReleaseWorkflowTests.Step(verify, step));
        }

        // Compared and started: the downloaded file, the one whose hash the job gives to release.
        Assert.Contains(
            " \"downloaded/prwatch-$RELEASE_VERSION-linux-arm64.tar.gz\"\n",
            ReleaseWorkflowTests.Step(verify, "Compare the containers"),
            StringComparison.Ordinal);
        Assert.Contains(
            "check-container.sh \"downloaded/prwatch-$RELEASE_VERSION-linux-arm64.tar.gz\" \"$RELEASE_VERSION\"\n",
            ReleaseWorkflowTests.Step(verify, "Start the downloaded container"),
            StringComparison.Ordinal);
        Assert.Contains("container_sha256: ${{ steps.hash.outputs.container_sha256 }}\n", linux, StringComparison.Ordinal);
        Assert.Contains("container_sha256: ${{ steps.check.outputs.container_sha256 }}\n", verify, StringComparison.Ordinal);
        foreach (string job in new[] { linux, verify })
        {
            Assert.Single(Regex.Matches(job, @"secrets\."));
            Assert.Contains("secrets.", ReleaseWorkflowTests.Step(job, "Restore"), StringComparison.Ordinal);
            Assert.Single(Regex.Matches(job, @"github\.token"));
            Assert.Contains("github.token", ReleaseWorkflowTests.Step(job, "Check the RoomKit package"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Ci_BuildsTwice_AndRunsTheReleasesScripts()
    {
        string ci = ReleaseWorkflowTests.Job(RepoFiles.Read(".github/workflows/ci.yml"), "container");

        Assert.Contains("    runs-on: ubuntu-24.04-arm\n", ci, StringComparison.Ordinal);
        Assert.Contains("    permissions:\n      contents: read\n      packages: read\n    timeout-minutes: 30\n", ci, StringComparison.Ordinal);
        Assert.Equal(
            [
                "Check out", "Set up .NET 10", "Restore", "Check the RoomKit package", "Publish", "Remove the first build",
                "Publish again", "Build the containers", "Compare the containers", "Start the container",
            ],
            ReleaseWorkflowTests.StepNames(ci));
        Assert.Contains("-o \"$RUNNER_TEMP/publish-1\"\n", ReleaseWorkflowTests.Step(ci, "Publish"), StringComparison.Ordinal);
        Assert.Contains("-o \"$RUNNER_TEMP/publish-2\"\n", ReleaseWorkflowTests.Step(ci, "Publish again"), StringComparison.Ordinal);
        Assert.Equal(
            "sh .github/scripts/build-container.sh \"$RUNNER_TEMP/publish-1\" 0.0.0-ci dist\n" +
                "sh .github/scripts/build-container.sh \"$RUNNER_TEMP/publish-2\" 0.0.0-ci downloaded\n",
            ReleaseWorkflowTests.RunScript(ReleaseWorkflowTests.Step(ci, "Build the containers")));
        Assert.StartsWith(
            "python3 -I .github/scripts/container-image.py compare 0.0.0-ci dist/",
            ReleaseWorkflowTests.RunScript(ReleaseWorkflowTests.Step(ci, "Compare the containers")),
            StringComparison.Ordinal);
        Assert.StartsWith(
            "sh .github/scripts/check-container.sh downloaded/",
            ReleaseWorkflowTests.RunScript(ReleaseWorkflowTests.Step(ci, "Start the container")),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Docs_SayWhatIsInTheContainer_HowItIsChecked_AndHowItsBaseIsUpdated()
    {
        string text = Regex.Replace(RepoFiles.Read("docs/container.md"), @"\s+", " ");

        foreach (string part in new[]
        {
            "prwatch-<version>-linux-arm64.tar.gz", "localhost/prwatch:<version>", "without the worker", "--TailnetHost <host>",
            "--source-ref refs/heads/main", "--source-ref refs/heads/develop", "read-only", "`linux-verify`",
            "`compare-release.py`", "/health", "Dependabot", "once a month", "develop",
            "no Mac release either", "1 MiB",
        })
        {
            Assert.Contains(part, text, StringComparison.Ordinal);
        }

        Assert.Contains("(docs/container.md)", RepoFiles.Read("README.md"), StringComparison.Ordinal);
        Assert.Contains("(docs/container.md)", RepoFiles.Read("CLAUDE.md"), StringComparison.Ordinal);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Build_PacksTheFileThatDockerLoads_FromThePublishOutputAlone()
    {
        ArrangeBuild(NewImage());

        (int code, _, string error) = RunStep("linux", "Build the container");

        Assert.True(code == 0, error);
        string[] calls = File.ReadAllLines(Log);
        string from = RepoFiles.Read("container/Dockerfile").Split('\n').Single(line => line.StartsWith("FROM ", StringComparison.Ordinal))[5..];
        Assert.Equal("pull --quiet --platform linux/arm64 " + from, calls[0]);
        Assert.StartsWith("image inspect --format {{json .RootFS.Layers}} mcr.microsoft.com/dotnet/aspnet@sha256:", calls[1], StringComparison.Ordinal);
        Assert.StartsWith("build --platform linux/arm64 --network none --no-cache --file ", calls[2], StringComparison.Ordinal);
        Assert.Contains(" --tag " + Image + " ", calls[2], StringComparison.Ordinal);
        Assert.StartsWith("save --output ", calls[3], StringComparison.Ordinal);
        Assert.Equal(4, calls.Length);
        Assert.DoesNotContain(calls, call => call.Contains("--secret", StringComparison.Ordinal) || call.Contains("--build-arg", StringComparison.Ordinal));
        // The context is the publish output and nothing else.
        Assert.Equal(
            ["./PRWatch", "./PRWatch.deps.json", "./wwwroot/index.html"],
            File.ReadAllLines(Path.Combine(folder, "context")).Order(StringComparer.Ordinal));

        List<(string Name, byte[] Bytes)> members = Members(Path.Combine(Checkout, "dist", FileName));
        Assert.Equal(5, members.Count);
        Assert.Equal(Hash(members[0].Bytes) + ".json", members[0].Name);
        Assert.Equal([BaseOne, BaseTwo], [members[1].Bytes, members[2].Bytes]);
        Assert.Equal(Hash(members[3].Bytes) + ".tar", members[3].Name);
        Assert.Equal("manifest.json", members[4].Name);
        using JsonDocument manifest = JsonDocument.Parse(members[4].Bytes);
        JsonElement entry = Assert.Single(manifest.RootElement.EnumerateArray());
        Assert.Equal(members[0].Name, entry.GetProperty("Config").GetString());
        Assert.Equal([Image], entry.GetProperty("RepoTags").EnumerateArray().Select(tag => tag.GetString()));
        Assert.Equal(
            members[1..4].Select(member => member.Name),
            entry.GetProperty("Layers").EnumerateArray().Select(layer => layer.GetString()));
        using JsonDocument config = JsonDocument.Parse(members[0].Bytes);
        Assert.Equal("linux", config.RootElement.GetProperty("os").GetString());
        Assert.Equal("arm64", config.RootElement.GetProperty("architecture").GetString());
    }

    /// <summary>Docker's other image store saves its layers gzipped.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Build_OfGzippedLayers_GivesTheSameFile()
    {
        ArrangeBuild(NewImage());
        Assert.Equal(0, RunStep("linux", "Build the container").Code);
        byte[] plain = File.ReadAllBytes(Path.Combine(Checkout, "dist", FileName));

        ArrangeBuild(NewImage(), zipped: true);
        (int code, _, string error) = RunStep("linux", "Build the container");

        Assert.True(code == 0, error);
        Assert.Equal(plain, File.ReadAllBytes(Path.Combine(Checkout, "dist", FileName)));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("worker program", "The publish output holds the worker")]
    [InlineData("worker in deps", "PRWatch.deps.json names the worker")]
    [InlineData("no program", "The publish output has no program PRWatch")]
    [InlineData("no page", "The publish output has no wwwroot/index.html")]
    [InlineData("link", "The publish output holds something that is neither a file nor a folder")]
    [InlineData("pull fails", "")]
    [InlineData("build fails", "")]
    [InlineData("save fails", "")]
    [InlineData("two layers", "the image is not the pinned base plus exactly one layer")]
    [InlineData("other base", "the image is not the pinned base plus exactly one layer")]
    [InlineData("amd64", "the saved image is not for linux/arm64")]
    [InlineData("root", "the saved image has no ordinary numeric user")]
    [InlineData("no user", "the saved image has no ordinary numeric user")]
    [InlineData("other name", "the saved image has another name")]
    [InlineData("changed layer", "a saved layer does not match its digest")]
    public void Build_FailsTheStep_AndLeavesNoFile(string scene, string message)
    {
        TestImage image = scene switch
        {
            "two layers" => NewImage() with { Layers = [BaseOne, BaseTwo, Encoding.UTF8.GetBytes("extra"), AppLayer()] },
            "other base" => NewImage() with { Layers = [BaseTwo, BaseOne, AppLayer()] },
            "amd64" => NewImage() with { Architecture = "amd64" },
            "root" => NewImage() with { User = "0:0" },
            "no user" => NewImage() with { User = "" },
            "other name" => NewImage() with { Tag = "localhost/prwatch:9.9.9" },
            _ => NewImage(),
        };
        ArrangeBuild(image, changeLayer: scene == "changed layer");
        switch (scene)
        {
            case "worker program":
                File.WriteAllText(Path.Combine(Publish, "PRWatch.Worker"), "worker\n");
                break;
            case "worker in deps":
                File.WriteAllText(Path.Combine(Publish, "PRWatch.deps.json"), "{\"PRWatch.Worker/1.0.0\":{}}\n");
                break;
            case "no program":
                File.Delete(Path.Combine(Publish, "PRWatch"));
                break;
            case "no page":
                File.Delete(Path.Combine(Publish, "wwwroot", "index.html"));
                break;
            case "link":
                File.CreateSymbolicLink(Path.Combine(Publish, "link"), "/etc/hosts");
                break;
            default:
                break;
        }

        Dictionary<string, string> env = new() { ["FAKE_FAILS"] = scene.Replace(" fails", "", StringComparison.Ordinal) };

        (int code, _, string error) = RunStep("linux", "Build the container", env);

        Assert.NotEqual(0, code);
        if (message.Length > 0)
        {
            Assert.EndsWith(message + "\n", error, StringComparison.Ordinal);
        }

        string dist = Path.Combine(Checkout, "dist");
        Assert.True(!Directory.Exists(dist) || !Directory.EnumerateFileSystemEntries(dist).Any());
    }

    /// <summary>Two builds differ in their times and in the Last-Modified values, and in nothing else.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(TarEntryFormat.Pax)]
    [InlineData(TarEntryFormat.Ustar)]
    public void Compare_AcceptsAnotherBuildOfTheSameImage(TarEntryFormat format)
    {
        TestImage image = NewImage() with { Layers = [BaseOne, BaseTwo, AppLayer(format: format)] };
        TestImage other = image with
        {
            Created = "2026-12-31T11:00:00.5Z",
            Layers = [BaseOne, BaseTwo, AppLayer(modified: "Thu, 31 Dec 2026 11:00:00 GMT", time: 1_800_000_000, format: format)],
        };

        (int code, _, string error) = Compare(image, other);

        Assert.True(code == 0, error);
        Assert.Equal("", error);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("amd64", "the downloaded image is not for linux/arm64")]
    [InlineData("root", "the downloaded image has no ordinary numeric user")]
    [InlineData("other user", "the image configs differ")]
    [InlineData("environment", "the image configs differ")]
    [InlineData("entrypoint", "the image configs differ")]
    [InlineData("bad time", "the downloaded image config has a malformed creation time")]
    [InlineData("extra layer", "the images have a different number of layers")]
    [InlineData("missing layer", "the images have a different number of layers")]
    [InlineData("other base", "the images have different base layers")]
    [InlineData("changed file", "the last layers of the images differ")]
    [InlineData("missing file", "the last layers of the images differ")]
    [InlineData("extra file", "the last layers of the images differ")]
    [InlineData("file outside app", "the last layers of the images differ")]
    [InlineData("mode", "the last layers of the images differ")]
    [InlineData("owner", "the last layers of the images differ in an owner, an attribute or another header field")]
    [InlineData("attribute", "the last layers of the images differ in an owner, an attribute or another header field")]
    [InlineData("global size", "the last layer of the downloaded image has a member or header in an unexpected form")]
    [InlineData("global path", "the last layer of the downloaded image has a member or header in an unexpected form")]
    [InlineData("GNU long name", "the last layer of the downloaded image has a member or header in an unexpected form")]
    [InlineData("other record", "the last layer of the downloaded image has a member or header in an unexpected form")]
    [InlineData("size record", "the last layer of the downloaded image has a member or header in an unexpected form")]
    [InlineData("binary size", "the last layer of the downloaded image has a member or header in an unexpected form")]
    [InlineData("folder with a size", "the last layer of the downloaded image has a member or header in an unexpected form")]
    [InlineData("bytes in padding", "the last layer of the downloaded image has a member or header in an unexpected form")]
    [InlineData("raw name", "the last layers of the images differ in an owner, an attribute or another header field")]
    [InlineData("bytes after layer", "the last layer of the downloaded image has bytes after its last member")]
    [InlineData("other name", "the downloaded manifest.json is not the expected one")]
    public void Compare_RefusesAnyOtherImage(string scene, string message)
    {
        TestImage good = NewImage();
        TestImage bad = scene switch
        {
            "amd64" => good with { Architecture = "amd64" },
            "root" => good with { User = "0:0" },
            "other user" => good with { User = "1000:1000" },
            "environment" => good with { Env = "DOTNET_STARTUP_HOOKS=/app/x.dll" },
            "entrypoint" => good with { Entrypoint = "/bin/sh" },
            "bad time" => good with { Created = "a hidden text" },
            "extra layer" => good with { Layers = [BaseOne, BaseTwo, Encoding.UTF8.GetBytes("extra"), AppLayer()] },
            "missing layer" => good with { Layers = [BaseOne, AppLayer()] },
            "other base" => good with { Layers = [BaseOne, Encoding.UTF8.GetBytes("another base"), AppLayer()] },
            "bytes after layer" => good with { Layers = [BaseOne, BaseTwo, [.. AppLayer(), .. Encoding.UTF8.GetBytes("more")]] },
            "other name" => good with { Tag = "localhost/prwatch:9.9.9" },
            _ => good with { Layers = [BaseOne, BaseTwo, AppLayer(scene)] },
        };

        (int code, _, string error) = Compare(good, bad);

        Assert.Equal(1, code);
        Assert.EndsWith(message + "\n", error, StringComparison.Ordinal);
    }

    /// <summary>A file that Docker could read in another way than the comparison is refused as a whole.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("extra member", "the downloaded file does not end after its last member")]
    [InlineData("bytes at the end", "the downloaded file does not end after its last member")]
    [InlineData("header", "the downloaded file has an unexpected member or header")]
    [InlineData("layer", "a layer of the downloaded image does not match its digest")]
    [InlineData("config", "the downloaded image config does not match its digest")]
    [InlineData("cut", "cannot read the downloaded file")]
    [InlineData("not a gzip", "cannot read the downloaded file")]
    public void Compare_RefusesAFileInAnotherForm(string scene, string message)
    {
        PrepareCheckout();
        string built = Path.Combine(Checkout, "dist", FileName);
        string downloaded = Path.Combine(Checkout, "downloaded", FileName);
        WritePacked(NewImage(), built);
        byte[] tar = Unzip(built);
        int config = (int)Octal(tar, 124);
        int firstLayer = 512 + ((config + 511) / 512 * 512);
        byte[] changed = [.. tar];
        switch (scene)
        {
            case "extra member":
                changed = [.. tar[..^1024], .. Member(tar[..512], "manifest.json", Encoding.UTF8.GetBytes("[]")), .. new byte[1024]];
                break;
            case "bytes at the end":
                changed = [.. tar, 1];
                break;
            case "header":
                // The mode of the first member, with a new checksum.
                "0000755"u8.CopyTo(changed.AsSpan(100));
                WriteChecksum(changed);
                break;
            case "layer":
                changed[firstLayer + 512] ^= 1;
                break;
            case "config":
                changed[512 + Encoding.UTF8.GetString(tar, 512, config).IndexOf("arm64", StringComparison.Ordinal)] ^= 1;
                break;
            case "cut":
                changed = tar[..(firstLayer + 512 + 4)];
                break;
            default:
                break;
        }

        WriteZipped(downloaded, changed);
        if (scene == "not a gzip")
        {
            File.WriteAllText(downloaded, "text");
        }

        (int code, _, string error) = RunStep("linux-verify", "Compare the containers");

        Assert.Equal(1, code);
        Assert.Equal(message + "\n", error);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("good", 0)]
    [InlineData("extra", 1)]
    [InlineData("hidden", 1)]
    [InlineData("symlink", 1)]
    [InlineData("missing", 1)]
    public void VerifyCheckStep_HashesOnlyTheOneRegularFile(string scene, int exit)
    {
        PrepareCheckout();
        string downloaded = Path.Combine(Checkout, "downloaded");
        Directory.CreateDirectory(downloaded);
        string file = Path.Combine(downloaded, FileName);
        byte[] bytes = Encoding.UTF8.GetBytes("container bytes");
        if (scene == "symlink")
        {
            File.WriteAllBytes(Path.Combine(folder, "real"), bytes);
            File.CreateSymbolicLink(file, Path.Combine(folder, "real"));
        }
        else if (scene != "missing")
        {
            File.WriteAllBytes(file, bytes);
        }

        if (scene is "extra" or "hidden")
        {
            File.WriteAllText(Path.Combine(downloaded, scene == "extra" ? "more" : ".more"), "x");
        }

        string output = Path.Combine(folder, "github-output");
        File.WriteAllText(output, "");

        (int code, _, _) = RunStep(
            "linux-verify", "Check and hash the downloaded container file", new() { ["GITHUB_OUTPUT"] = output });

        Assert.Equal(exit, code);
        Assert.Equal(exit == 0 ? "container_sha256=" + Hash(bytes) + "\n" : "", File.ReadAllText(output));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Start_RunsTheContainerLockedDown_AndPassesOnTheExactVersion()
    {
        ArrangeStart();

        // The first two requests find nobody listening yet.
        (int code, string output, string error) = RunStep(
            "linux-verify", "Start the downloaded container", new() { ["FAKE_REFUSED"] = "2" });

        Assert.True(code == 0, error);
        string[] calls = File.ReadAllLines(Log);
        string run = Assert.Single(calls, call => call.StartsWith("run ", StringComparison.Ordinal));
        Match match = Regex.Match(
            run,
            "^run --detach --name (prwatch-check-[0-9]+) --pull never --platform linux/arm64 --read-only --cap-drop ALL " +
                "--security-opt no-new-privileges --network host --volume ([^ :]+/data):/data " +
                Regex.Escape(Image) + " --TailnetHost " + Regex.Escape(Host) + "$");
        Assert.True(match.Success, run);
        // The file's own image, not one that was on the machine before, and its container is gone afterwards.
        int removed = Array.IndexOf(calls, "image rm --force " + Image);
        int loaded = Array.IndexOf(calls, "load --input downloaded/" + FileName);
        Assert.True(removed >= 0 && loaded > removed && Array.IndexOf(calls, run) > loaded);
        Assert.Equal("rm --force " + match.Groups[1].Value, calls[^1]);
        Assert.False(Directory.Exists(Path.GetDirectoryName(match.Groups[2].Value)));

        string[] sudo = File.ReadAllLines(Path.Combine(folder, "sudo-calls"));
        Assert.Equal("install -d -m 0700 -o 1654 -g 1654 " + match.Groups[2].Value, sudo[0]);
        Assert.Equal(2, File.ReadAllLines(Path.Combine(folder, "sleep-calls")).Length);
        Assert.All(
            File.ReadAllLines(Path.Combine(folder, "curl-calls")),
            call => Assert.EndsWith(" http://127.0.0.1:8101/health", call, StringComparison.Ordinal));
        Assert.EndsWith(
            "Machine: aarch64\nUser id: 1654\nRead-only root file system: true\nHealth check answered with version: " +
                Version + "\n",
            output,
            StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("FAKE_FAILS", "load", "", false)]
    [InlineData("FAKE_FAILS", "run", "", true)]
    [InlineData("FAKE_PLATFORM", "linux/amd64", "The image is for linux/amd64, not linux/arm64", false)]
    [InlineData("FAKE_USER", "", "The image's user is not an ordinary numeric user:group", false)]
    [InlineData("FAKE_USER", "0:0", "The image's user is not an ordinary numeric user:group", false)]
    [InlineData("FAKE_USER", "1654:0", "The image's user is not an ordinary numeric user:group", false)]
    [InlineData("FAKE_USER", "app", "The image's user is not an ordinary numeric user:group", false)]
    [InlineData("FAKE_RUNNING", "false", "The container stopped after it answered", true)]
    [InlineData("FAKE_ANSWER", "{\"version\":\"0.2.0\"}", "The health check did not answer 200 with version " + Version, true)]
    [InlineData("FAKE_ANSWER", "{\"version\":\"0.2.1-develop.77\"}", "The health check did not answer 200 with version " + Version, true)]
    [InlineData("FAKE_ANSWER", "", "The health check did not answer 200 with version " + Version, true)]
    [InlineData("FAKE_CODE", "503", "The health check did not answer 200 with version " + Version, true)]
    [InlineData("FAKE_REFUSED", "1000", "The container did not answer within 60 s", true)]
    [InlineData("FAKE_READ_ONLY", "false", "The container's root file system is not read-only", true)]
    [InlineData("FAKE_UID", "0", "The program does not run as the image's user", true)]
    [InlineData("FAKE_CAPS", "00000000a80425fb", "The program has capabilities", true)]
    [InlineData("FAKE_NO_NEW", "0", "The program can gain new privileges", true)]
    public void Start_FailsTheStep_AndRemovesTheContainer(string name, string value, string message, bool started)
    {
        ArrangeStart();

        (int code, string output, string error) = RunStep(
            "linux-verify", "Start the downloaded container", new() { [name] = value });

        Assert.NotEqual(0, code);
        Assert.DoesNotContain("Health check answered", output, StringComparison.Ordinal);
        if (message.Length > 0)
        {
            Assert.EndsWith(message + "\n", error, StringComparison.Ordinal);
        }

        AssertRemoved(started);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Start_OfAContainerThatExits_FailsAtOnce_WithItsLog()
    {
        ArrangeStart();

        (int code, _, string error) = RunStep(
            "linux-verify", "Start the downloaded container", new() { ["FAKE_REFUSED"] = "1000", ["FAKE_RUNNING"] = "false" });

        Assert.Equal(1, code);
        Assert.EndsWith("log of the container\nThe container stopped before it answered\n", error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(folder, "sleep-calls")));
        AssertRemoved(started: true);
    }

    /// <summary>Each try takes at most one second for the request and one of waiting.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Start_WithoutAnAnswer_TriesForAtMost60Seconds()
    {
        ArrangeStart();

        Assert.Equal(1, RunStep("linux-verify", "Start the downloaded container", new() { ["FAKE_REFUSED"] = "1000" }).Code);

        string[] requests = File.ReadAllLines(Path.Combine(folder, "curl-calls"));
        Assert.Equal(30, requests.Length);
        Assert.All(requests, call => Assert.Contains(" --max-time 1 ", call, StringComparison.Ordinal));
        Assert.Equal(Enumerable.Repeat("1", 30), File.ReadAllLines(Path.Combine(folder, "sleep-calls")));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Start_OnAnotherMachine_RunsNothing()
    {
        ArrangeStart();

        (int code, _, string error) = RunStep(
            "linux-verify", "Start the downloaded container", new() { ["FAKE_MACHINE"] = "x86_64" });

        Assert.Equal(1, code);
        Assert.Equal("This machine is x86_64, not aarch64\n", error);
        Assert.False(File.Exists(Log));
    }

    private void AssertRemoved(bool started)
    {
        string[] calls = File.ReadAllLines(Log);
        Assert.Equal(started, calls.Any(call => call.StartsWith("run ", StringComparison.Ordinal)));
        Assert.StartsWith("rm --force prwatch-check-", calls[^1], StringComparison.Ordinal);

        // The script's own folder, from the calls: macOS's mktemp doesn't use TMPDIR.
        string[] sudo = File.ReadAllLines(Path.Combine(folder, "sudo-calls"));
        Assert.StartsWith("rm -rf /", sudo[^1], StringComparison.Ordinal);
        string work = sudo[^1]["rm -rf ".Length..];
        Assert.False(Directory.Exists(work));
        if (started)
        {
            Assert.Equal("install -d -m 0700 -o 1654 -g 1654 " + work + "/data", sudo[0]);
        }
    }

    /// <summary>An image as the tests need it: its layers, the last of them the one with the page.</summary>
    private sealed record TestImage(
        string Architecture, string User, string Env, string Entrypoint, string Created, string Tag, byte[][] Layers)
    {
        public byte[] Config()
        {
            object config = new
            {
                architecture = Architecture,
                config = new { User, Env = new[] { Env }, Entrypoint = new[] { Entrypoint } },
                created = Created,
                history = new object[] { new { created = "2026-12-01T00:00:00Z", created_by = "base" }, new { created = Created, created_by = "COPY" } },
                os = "linux",
                rootfs = new { type = "layers", diff_ids = Layers.Select(layer => "sha256:" + Hash(layer)).ToArray() },
            };
            return JsonSerializer.SerializeToUtf8Bytes(config);
        }
    }

    private static TestImage NewImage()
    {
        return new TestImage(
            "arm64", "1654:1654", "DOTNET_EnableDiagnostics=0", "/app/PRWatch", "2026-12-31T10:00:00.123456789Z", Image,
            [BaseOne, BaseTwo, AppLayer()]);
    }

    /// <summary>The layer that holds <c>/app</c>; <paramref name="scene"/> changes one thing in it.</summary>
    private static byte[] AppLayer(
        string scene = "", string modified = "Thu, 31 Dec 2026 10:00:00 GMT", long time = 1_700_000_000,
        TarEntryFormat format = TarEntryFormat.Pax)
    {
        const string Page = "<!doctype html>\n";
        using MemoryStream buffer = new();
        using (TarWriter writer = new(buffer, TarEntryFormat.Pax, leaveOpen: true))
        {
            void Add(TarEntryType type, string name, UnixFileMode mode, string content = "", int owner = 0, string attribute = "")
            {
                Dictionary<string, string> extra = [];
                if (attribute.Length > 0)
                {
                    extra["SCHILY.xattr.security.capability"] = attribute;
                }

                PosixTarEntry entry = format == TarEntryFormat.Ustar
                    ? new UstarTarEntry(type, name)
                    : new PaxTarEntry(type, name, extra);
                entry.Mode = mode;
                entry.Uid = owner;
                entry.ModificationTime = DateTimeOffset.FromUnixTimeSeconds(time);
                if (type == TarEntryType.RegularFile)
                {
                    entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content));
                }

                writer.WriteEntry(entry);
            }

            Add(TarEntryType.Directory, "app/", Exec);
            Add(
                TarEntryType.RegularFile, "app/PRWatch", scene == "mode" ? Exec | UnixFileMode.SetUser : Exec,
                scene == "changed file" ? "another program\n" : "program\n", scene == "owner" ? 1654 : 0,
                scene == "attribute" ? "x" : "");
            Add(
                TarEntryType.RegularFile, "app/PRWatch.staticwebassets.endpoints.json", Plain,
                "{\"Version\":1,\"Endpoints\":[{\"Route\":\"index.html\",\"ResponseHeaders\":[" +
                    "{\"Name\":\"Last-Modified\",\"Value\":\"" + modified + "\"}]}]}\n");
            Add(TarEntryType.Directory, "app/wwwroot/", Exec);
            if (scene == "global size")
            {
                // Python takes the global size, so it sees the right page; Docker writes the whole member.
                writer.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(
                    new Dictionary<string, string> { ["size"] = Page.Length.ToString(CultureInfo.InvariantCulture) }));
                Add(TarEntryType.RegularFile, "app/wwwroot/index.html", Plain, Page + "<script src=more.js></script>\n");
            }
            else if (scene == "global path")
            {
                // Python takes the global name; Docker writes the file that the member itself names.
                writer.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(
                    new Dictionary<string, string> { ["path"] = "app/wwwroot/index.html" }));
                format = TarEntryFormat.Ustar;
                Add(TarEntryType.RegularFile, "etc/ld.so.preload", Plain, Page);
            }
            else if (scene != "missing file")
            {
                Add(TarEntryType.RegularFile, "app/wwwroot/index.html", Plain, Page);
            }

            if (scene == "GNU long name")
            {
                writer.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, "app/" + new string('a', 120)) { Mode = Plain });
            }

            if (scene == "extra file")
            {
                Add(TarEntryType.RegularFile, "app/wwwroot/more.js", Plain, "more\n");
            }
            else if (scene == "file outside app")
            {
                Add(TarEntryType.Directory, "etc/", Exec);
                Add(TarEntryType.RegularFile, "etc/ld.so.preload", Plain, "/app/x.so\n");
            }
        }

        byte[] layer = buffer.ToArray();
        switch (scene)
        {
            case "other record":
                Replace(layer, " mtime=", " xtime=");
                break;
            case "size record":
                Replace(layer, " mtime=1700000000\n", " size=00000000016\n");
                break;
            case "raw name":
                // Its own extended header still gives the right name.
                ChangeHeader(layer, "app/wwwroot/index.html", 0, "etc/ld.so.preload\0\0\0\0\0"u8);
                break;
            case "binary size":
                ChangeHeader(layer, "app/wwwroot/index.html", 124, [0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)Page.Length]);
                break;
            case "folder with a size":
                ChangeHeader(layer, "app/wwwroot/", 124, "00000001000"u8);
                break;
            case "bytes in padding":
                layer[HeaderAt(layer, "app/wwwroot/index.html") + 512 + Page.Length] = 1;
                break;
            default:
                break;
        }

        return layer;
    }

    /// <summary>Replaces the first match by a text of the same length.</summary>
    private static void Replace(byte[] layer, string old, string text)
    {
        int at = layer.AsSpan().IndexOf(Encoding.ASCII.GetBytes(old));
        Assert.True(at > 0 && old.Length == text.Length);
        Encoding.ASCII.GetBytes(text).CopyTo(layer, at);
    }

    /// <summary>Where the member's own header starts, after its extended one.</summary>
    private static int HeaderAt(byte[] layer, string name)
    {
        byte[] start = Encoding.ASCII.GetBytes(name + "\0");
        return Enumerable.Range(0, layer.Length / 512).Select(block => block * 512)
            .Single(at => layer.AsSpan(at).StartsWith(start) && layer[at + 156] != (byte)'x');
    }

    private static void ChangeHeader(byte[] layer, string name, int field, ReadOnlySpan<byte> bytes)
    {
        int at = HeaderAt(layer, name);
        byte[] header = layer[at..(at + 512)];
        bytes.CopyTo(header.AsSpan(field));
        WriteChecksum(header);
        header.CopyTo(layer, at);
    }

    private void PrepareCheckout()
    {
        string scripts = Path.Combine(Checkout, ".github", "scripts");
        Directory.CreateDirectory(scripts);
        Directory.CreateDirectory(Path.Combine(Checkout, "container"));
        Directory.CreateDirectory(Path.Combine(folder, "tmp"));
        foreach (string script in new[] { "build-container.sh", "container-image.py", "check-container.sh", "compare-release.py" })
        {
            File.WriteAllText(Path.Combine(scripts, script), RepoFiles.Read(".github/scripts/" + script));
        }

        File.WriteAllText(Path.Combine(Checkout, "container", "Dockerfile"), RepoFiles.Read("container/Dockerfile"));
    }

    /// <summary>A publish output, and a stand-in <c>docker</c> that saves <paramref name="image"/>.</summary>
    private void ArrangeBuild(TestImage image, bool zipped = false, bool changeLayer = false)
    {
        PrepareCheckout();
        Directory.CreateDirectory(Path.Combine(Publish, "wwwroot"));
        WriteExecutable(Path.Combine(Publish, "PRWatch"), "program\n");
        File.WriteAllText(Path.Combine(Publish, "PRWatch.deps.json"), "{\"PRWatch/1.0.0\":{}}\n");
        File.WriteAllText(Path.Combine(Publish, "wwwroot", "index.html"), "<!doctype html>\n");

        string saved = Path.Combine(folder, "saved.tar");
        using (FileStream file = File.Create(saved))
        using (TarWriter writer = new(file, TarEntryFormat.Pax))
        {
            List<string> names = [];
            void Add(string name, byte[] bytes)
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(bytes) });
            }

            foreach (byte[] layer in image.Layers)
            {
                names.Add("blobs/sha256/" + names.Count);
                byte[] bytes = changeLayer && names.Count == image.Layers.Length ? [.. layer, 0] : layer;
                Add(names[^1], zipped ? Zip(bytes) : bytes);
            }

            Add("blobs/sha256/config", image.Config());
            Add("manifest.json", JsonSerializer.SerializeToUtf8Bytes(
                new[] { new { Config = "blobs/sha256/config", RepoTags = new[] { image.Tag }, Layers = names } }));
        }

        string layers = JsonSerializer.Serialize(new[] { "sha256:" + Hash(BaseOne), "sha256:" + Hash(BaseTwo) });
        WriteFake("docker", $$"""
            printf '%s\n' "$*" >>'{{Log}}'
            [ "$1" != "$FAKE_FAILS" ] || exit 1
            case "$1" in
                image) printf '%s\n' '{{layers}}' ;;
                build)
                    for context; do :; done
                    (cd "$context" && find . -type f) >'{{folder}}/context' ;;
                save) cp '{{saved}}' "$3" ;;
            esac

            """);
    }

    /// <summary>A stand-in <c>docker</c> with one good container; each <c>FAKE_</c> variable changes one thing.</summary>
    private void ArrangeStart()
    {
        PrepareCheckout();
        Directory.CreateDirectory(Path.Combine(Checkout, "downloaded"));
        File.WriteAllText(Path.Combine(Checkout, "downloaded", FileName), "the image");
        WriteFake("docker", $$"""
            printf '%s\n' "$*" >>'{{Log}}'
            [ "$1" != "$FAKE_FAILS" ] || exit 1
            case "$*" in
                *.Architecture*) echo "${FAKE_PLATFORM-linux/arm64}" ;;
                *.Config.User*) echo "${FAKE_USER-1654:1654}" ;;
                *.State.Running*) echo "${FAKE_RUNNING-true}" ;;
                *.ReadonlyRootfs*) echo "${FAKE_READ_ONLY-true}" ;;
                logs*) echo 'log of the container' ;;
                exec*)
                    uid=${FAKE_UID-1654}
                    caps=${FAKE_CAPS-0000000000000000}
                    printf 'Name:\tPRWatch\nUid:\t%s\t%s\t%s\t%s\n' "$uid" "$uid" "$uid" "$uid"
                    printf 'CapInh:\t0000000000000000\nCapPrm:\t%s\nCapEff:\t%s\nCapBnd:\t%s\n' "$caps" "$caps" "$caps"
                    printf 'NoNewPrivs:\t%s\n' "${FAKE_NO_NEW-1}" ;;
            esac

            """);
        WriteFake("curl", $$"""
            printf '%s\n' "$*" >>'{{folder}}/curl-calls'
            [ "$(($(wc -l <'{{folder}}/curl-calls')))" -gt "${FAKE_REFUSED-0}" ] || exit 7
            printf '%s\n%s' "${FAKE_ANSWER-$HEALTH}" "${FAKE_CODE-200}"

            """);
        // The test can't give a folder to another user; the call is recorded instead.
        WriteFake("sudo", $$"""
            printf '%s\n' "$*" >>'{{folder}}/sudo-calls'
            case "$1" in
                install) for target; do :; done; mkdir -m 0700 "$target" ;;
                rm) "$@" ;;
                *) exit 64 ;;
            esac

            """);
        WriteFake("uname", "echo \"${FAKE_MACHINE-aarch64}\"\n");
        WriteFake("sleep", "printf '%s\\n' \"$*\" >>'" + folder + "/sleep-calls'\n");
    }

    private (int Code, string Stdout, string Stderr) Compare(TestImage built, TestImage downloaded)
    {
        PrepareCheckout();
        WritePacked(built, Path.Combine(Checkout, "dist", FileName));
        WritePacked(downloaded, Path.Combine(Checkout, "downloaded", FileName));
        return RunStep("linux-verify", "Compare the containers");
    }

    /// <summary>Writes an image in the form that the script packs, also one that it would refuse to pack.</summary>
    private void WritePacked(TestImage image, string path)
    {
        byte[] template = HeaderOfPython();
        byte[] config = image.Config();
        List<byte> tar = [.. Member(template, Hash(config) + ".json", config)];
        foreach (byte[] layer in image.Layers)
        {
            tar.AddRange(Member(template, Hash(layer) + ".tar", layer));
        }

        string manifest = "[{\"Config\":\"" + Hash(config) + ".json\",\"RepoTags\":[\"" + image.Tag + "\"],\"Layers\":[" +
            string.Join(',', image.Layers.Select(layer => "\"" + Hash(layer) + ".tar\"")) + "]}]";
        tar.AddRange(Member(template, "manifest.json", Encoding.UTF8.GetBytes(manifest)));
        tar.AddRange(new byte[1024]);
        WriteZipped(path, [.. tar]);
    }

    /// <summary>The header that this machine's Python writes: its versions differ in the device fields.</summary>
    private byte[] HeaderOfPython()
    {
        (int code, string output, string error) = Run(
            [
                "python3", "-I", "-c",
                "import tarfile; i = tarfile.TarInfo('x'); i.mode = 0o644; print(i.tobuf(tarfile.USTAR_FORMAT).hex())",
            ],
            []);
        Assert.True(code == 0, error);
        return Convert.FromHexString(output.Trim());
    }

    /// <summary>One member with the template's header but its own name and size.</summary>
    private static byte[] Member(byte[] template, string name, byte[] bytes)
    {
        byte[] member = new byte[512 + ((bytes.Length + 511) / 512 * 512)];
        template.AsSpan(0, 512).CopyTo(member);
        member.AsSpan(0, 100).Clear();
        Encoding.ASCII.GetBytes(name).CopyTo(member, 0);
        Encoding.ASCII.GetBytes(Convert.ToString(bytes.Length, 8).PadLeft(11, '0')).CopyTo(member, 124);
        WriteChecksum(member);
        bytes.CopyTo(member, 512);
        return member;
    }

    private static void WriteChecksum(byte[] tar)
    {
        "        "u8.CopyTo(tar.AsSpan(148));
        int sum = tar.Take(512).Sum(value => value);
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, 148);
    }

    private static long Octal(byte[] tar, int at)
    {
        return Convert.ToInt64(Encoding.ASCII.GetString(tar, at, 11), 8);
    }

    private static List<(string Name, byte[] Bytes)> Members(string path)
    {
        List<(string Name, byte[] Bytes)> members = [];
        using MemoryStream tar = new(Unzip(path));
        using TarReader reader = new(tar);
        while (reader.GetNextEntry(copyData: true) is TarEntry entry)
        {
            using MemoryStream bytes = new();
            entry.DataStream?.CopyTo(bytes);
            members.Add((entry.Name, bytes.ToArray()));
        }

        return members;
    }

    private static byte[] Unzip(string path)
    {
        using GZipStream zip = new(File.OpenRead(path), CompressionMode.Decompress);
        using MemoryStream bytes = new();
        zip.CopyTo(bytes);
        return bytes.ToArray();
    }

    private static byte[] Zip(byte[] bytes)
    {
        using MemoryStream buffer = new();
        using (GZipStream zip = new(buffer, CompressionLevel.Optimal))
        {
            zip.Write(bytes);
        }

        return buffer.ToArray();
    }

    private static void WriteZipped(string path, byte[] tar)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Zip(tar));
    }

    private static string Hash(byte[] bytes)
    {
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private void WriteFake(string name, string body)
    {
        Directory.CreateDirectory(Bin);
        WriteExecutable(Path.Combine(Bin, name), "#!/bin/sh\n" + body.ReplaceLineEndings("\n"));
    }

    private static void WriteExecutable(string path, string text)
    {
        File.WriteAllText(path, text);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, Exec);
        }
    }

    private static string Workflow()
    {
        return RepoFiles.Read(".github/workflows/release.yml");
    }

    /// <summary>Runs one step of the release workflow as the runner does, in the copy of the scripts.</summary>
    private (int Code, string Stdout, string Stderr) RunStep(string job, string step, Dictionary<string, string>? env = null)
    {
        string script = Path.Combine(folder, "step.sh");
        File.WriteAllText(
            script, ReleaseWorkflowTests.RunScript(ReleaseWorkflowTests.Step(ReleaseWorkflowTests.Job(Workflow(), job), step)));
        return Run(["/bin/bash", "-e", script], env ?? []);
    }

    private (int Code, string Stdout, string Stderr) Run(string[] argv, Dictionary<string, string> env)
    {
        ProcessStartInfo start = new("/usr/bin/env")
        {
            WorkingDirectory = Directory.Exists(Checkout) ? Checkout : folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in argv)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment.Clear();
        start.Environment["PATH"] = Bin + ":/usr/bin:/bin";
        start.Environment["TMPDIR"] = Path.Combine(folder, "tmp");
        start.Environment["RUNNER_TEMP"] = Path.Combine(folder, "runner");
        start.Environment["RELEASE_VERSION"] = Version;
        start.Environment["HEALTH"] = Health;
        foreach (KeyValuePair<string, string> pair in env)
        {
            start.Environment[pair.Key] = pair.Value;
        }

        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();
        if (!process.WaitForExit(ProcessLimit))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail(argv[0] + " did not exit within " + ProcessLimit.TotalSeconds + " s");
        }

        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
