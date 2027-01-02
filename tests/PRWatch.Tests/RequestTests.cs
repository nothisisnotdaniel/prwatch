using System.Collections.Concurrent;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>The Consent, Merge and Cancel requests (backlog item 6): <c>POST /api/prs/review</c>,
/// <c>/api/prs/merge</c> and <c>/api/prs/cancel</c>, the checks against the last poll and the atomic, link-free
/// write of <c>factory/prs/&lt;repo&gt;-&lt;n&gt;/request.json</c>. Each test has its own temp folder, factory root,
/// fake <c>job.py</c>, fake runner and clock.</summary>
[Collection("RequestWriter")]
[UnsupportedOSPlatform("windows")]
public sealed partial class RequestTests
{
    private const string Sha = WatcherRig.ShaA;

    private const string Title = "SEEDED-TITLE-q81";

    private const string Author = "SEEDED-AUTHOR-q81";

    private const UnixFileMode Mode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const UnixFileMode Mode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static TheoryData<string> Actions => new() { "review", "merge", "cancel" };

    // --- AC-1: a valid request -------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("review", "Alpha", true)]
    [InlineData("review", "Alpha", false)]
    [InlineData("merge", "Alpha", false)]
    [InlineData("cancel", "Alpha", false)]
    [InlineData("merge", "factory", false)]
    public async Task Valid_Returns200_AndWritesExactlyActionHeadAndConsent_As0600(
        string action, string project, bool consent)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr(project, 7, Sha);

        using HttpResponseMessage response = await rig.Post(action, Body(action, project, 7, Sha, consent));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(["root", "action", "project", "number", "headSha"],
            answer.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal("claude", answer.RootElement.GetProperty("root").GetString());
        Assert.Equal(action, answer.RootElement.GetProperty("action").GetString());
        Assert.Equal(project, answer.RootElement.GetProperty("project").GetString());
        Assert.Equal(7, answer.RootElement.GetProperty("number").GetInt32());
        Assert.Equal(Sha, answer.RootElement.GetProperty("headSha").GetString());
        string file = Path.Combine(rig.Root, "factory", "prs", project + "-7", "request.json");
        AssertRequestFile(file, action, Sha, action == "review" && consent);
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [MemberData(nameof(Actions))]
    public async Task Valid_ReplacesAnExistingFile_AndMakesIt0600(string action)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 3, Sha);
        string folder = Path.Combine(rig.Root, "factory", "prs", "Alpha-3");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "request.json");
        File.WriteAllText(file, "{\"action\":\"old\",\"pad\":\"" + new string('x', 5000) + "\"}");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, Mode600 | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        using HttpResponseMessage first = await rig.Post(action, Body(action, "Alpha", 3, Sha, true));
        using HttpResponseMessage second = await rig.Post(action, Body(action, "Alpha", 3, Sha, false));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        AssertRequestFile(file, action, Sha, consent: false);
        Assert.Equal(["request.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    /// <summary>Job 1118: a registered device refuses each tap without Face ID; job 1129, AC-8: and each settings
    /// change, which saves nothing.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ARegisteredDevice_RefusesPlainTaps_AndPlainSettingsChanges()
    {
        List<string> without = await TapsAndSettings(registered: false);
        List<string> with = await TapsAndSettings(registered: true);

        Assert.Equal(8, without.Count);
        Assert.All(without.Where((_, index) => index % 2 == 0),
            answer => Assert.StartsWith("OK ", answer, StringComparison.Ordinal));
        Assert.Contains("\"pollMinutes\":7", without[6], StringComparison.Ordinal);
        foreach (int tap in new[] { 0, 2, 4, 6 })
        {
            Assert.Equal(["Conflict {\"error\":\"no_address\"}", "no file"], with[tap..(tap + 2)]);
        }
    }

    /// <summary>The answer to each tap and to a settings change, each followed by the file it wrote.</summary>
    private static async Task<List<string>> TapsAndSettings(bool registered)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 7, Sha);
        string data = rig.Factory.DataFolder;
        if (registered)
        {
            Assert.True(new DeviceFiles(data, rig.Factory.Clock).SaveList(
                [new PasskeySample(CodeSample.Challenge).Device(rig.Factory.Clock.GetUtcNow())]));
        }

        List<string> seen = [];
        foreach (string action in new[] { "review", "merge", "cancel" })
        {
            using HttpResponseMessage tap = await rig.Post(action, Body(action, "Alpha", 7, Sha, true));
            seen.Add(tap.StatusCode + " " + await tap.Content.ReadAsStringAsync());
            string file = Path.Combine(rig.Root, "factory", "prs", "Alpha-7", "request.json");
            seen.Add(File.Exists(file) ? File.ReadAllText(file) : "no file");
        }

        using HttpResponseMessage change = await rig.Client.PostAsync(PrWatchApp.SettingsRoute,
            new StringContent("{\"pollMinutes\":7}", Encoding.UTF8, "application/json"));
        seen.Add(change.StatusCode + " " + await change.Content.ReadAsStringAsync());
        string settings = Path.Combine(data, SettingsStore.FileName);
        seen.Add(File.Exists(settings) ? File.ReadAllText(settings) : "no file");
        return [.. seen.Select(text => text.Replace(rig.Root, "<root>", StringComparison.Ordinal)
            .Replace(rig.Factory.TempFolder, "<temp>", StringComparison.Ordinal))];
    }

    // --- AC-2: invalid bodies --------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("review", "big")]
    [InlineData("review", "[]")]
    [InlineData("review", "\"text\"")]
    [InlineData("review", "{not json")]
    [InlineData("review", "")]
    [InlineData("review", "extra-key")]
    [InlineData("review", "duplicate-key")]
    [InlineData("review", "unknown-project")]
    [InlineData("review", "not-a-project-folder")]
    [InlineData("review", "project-number")]
    [InlineData("review", "project-missing")]
    [InlineData("review", "number-zero")]
    [InlineData("review", "number-negative")]
    [InlineData("review", "number-too-big")]
    [InlineData("review", "number-fraction")]
    [InlineData("review", "number-exponent")]
    [InlineData("review", "number-string")]
    [InlineData("review", "number-missing")]
    [InlineData("review", "sha-upper")]
    [InlineData("review", "sha-short")]
    [InlineData("review", "sha-number")]
    [InlineData("review", "sha-missing")]
    [InlineData("review", "consent-missing")]
    [InlineData("review", "consent-string")]
    [InlineData("review", "consent-null")]
    [InlineData("merge", "consent-present")]
    [InlineData("cancel", "consent-present")]
    [InlineData("review", "root-missing")]
    [InlineData("merge", "root-missing")]
    [InlineData("cancel", "root-unknown")]
    [InlineData("review", "root-upper")]
    [InlineData("merge", "root-null")]
    [InlineData("review", "root-unset")]
    [InlineData("merge", "extra-key")]
    [InlineData("cancel", "sha-upper")]
    public async Task Invalid_Is400InvalidRequest_AndWritesNothing(string action, string rule)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 1, Sha);
        string sha = "\"" + Sha + "\"";
        string consent = action == "review" ? ",\"consent\":true" : "";
        string body = rule switch
        {
            "big" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + consent + new string(' ', RequestCommand.MaxBodyBytes) + "}",
            "[]" or "\"text\"" or "{not json" or "" => rule,
            "extra-key" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + consent + ",\"x\":1}",
            "duplicate-key" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + consent + "}",
            "unknown-project" => "{\"root\":\"claude\",\"project\":\"Gamma\",\"number\":1,\"headSha\":" + sha + consent + "}",
            "not-a-project-folder" => "{\"root\":\"claude\",\"project\":\"NotAProject\",\"number\":1,\"headSha\":" + sha + consent + "}",
            "project-number" => "{\"root\":\"claude\",\"project\":1,\"number\":1,\"headSha\":" + sha + consent + "}",
            "project-missing" => "{\"root\":\"claude\",\"number\":1,\"headSha\":" + sha + consent + "}",
            "root-missing" => "{\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + consent + "}",
            "root-unknown" => "{\"root\":\"wood\",\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + consent + "}",
            "root-upper" => "{\"root\":\"Claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + consent + "}",
            "root-null" => "{\"root\":null,\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + consent + "}",
            "root-unset" => "{\"root\":\"game\",\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + consent + "}",
            "number-zero" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":0,\"headSha\":" + sha + consent + "}",
            "number-negative" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":-1,\"headSha\":" + sha + consent + "}",
            "number-too-big" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1000000000,\"headSha\":" + sha + consent + "}",
            "number-fraction" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1.0,\"headSha\":" + sha + consent + "}",
            "number-exponent" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1e0,\"headSha\":" + sha + consent + "}",
            "number-string" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":\"1\",\"headSha\":" + sha + consent + "}",
            "number-missing" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"headSha\":" + sha + consent + "}",
            "sha-upper" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":\"" + Sha.ToUpperInvariant() + "\"" + consent + "}",
            "sha-short" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":\"" + Sha[..39] + "\"" + consent + "}",
            "sha-number" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":1" + consent + "}",
            "sha-missing" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1" + consent + "}",
            "consent-missing" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + "}",
            "consent-string" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + ",\"consent\":\"true\"}",
            "consent-null" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + ",\"consent\":null}",
            "consent-present" => "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":" + sha + ",\"consent\":false}",
            _ => throw new ArgumentException(rule),
        };

        using HttpResponseMessage response = await rig.Post(action, body);

        await AssertError(response, HttpStatusCode.BadRequest, "invalid_request");
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "factory", "prs")));
        Assert.Empty(rig.Status.Current.Taps);
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [MemberData(nameof(Actions))]
    public async Task WithoutAValidFactoryRoot_Is400InvalidRequest(string action)
    {
        using Rig rig = await Rig.Start(withRoot: false);
        rig.SeedPr("Alpha", 1, Sha);

        using HttpResponseMessage response = await rig.Post(action, Body(action, "Alpha", 1, Sha, true));

        await AssertError(response, HttpStatusCode.BadRequest, "invalid_request");
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "factory", "prs")));
        Assert.Empty(rig.Status.Current.Taps);
    }

    // --- AC-3: unknown and stale -----------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("review", "Alpha", 2, Sha, HttpStatusCode.NotFound, "unknown_pr")]
    [InlineData("merge", "Beta", 1, Sha, HttpStatusCode.NotFound, "unknown_pr")]
    [InlineData("cancel", "factory", 1, Sha, HttpStatusCode.NotFound, "unknown_pr")]
    [InlineData("review", "Alpha", 1, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaab", HttpStatusCode.Conflict, "stale_request")]
    [InlineData("merge", "Alpha", 1, WatcherRig.ShaB, HttpStatusCode.Conflict, "stale_request")]
    [InlineData("cancel", "Alpha", 1, WatcherRig.ShaB, HttpStatusCode.Conflict, "stale_request")]
    public async Task UnknownOrStale_GivesTheFixedCode_AndWritesNothing(
        string action, string project, int number, string head, HttpStatusCode code, string error)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 1, Sha);

        using HttpResponseMessage response = await rig.Post(action, Body(action, project, number, head, true));

        await AssertError(response, code, error);
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "factory", "prs")));
        Assert.Empty(rig.Status.Current.Taps);
        Assert.Null(Assert.Single(rig.Status.Current.Prs).Request);
    }

    // --- AC-4: links and the write ---------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("factory")]
    [InlineData("prs")]
    [InlineData("folder")]
    [InlineData("file")]
    public async Task ASymlinkOnThePath_Is500WriteFailed_AndLeavesItsTargetAlone(string place)
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-request-" + Guid.NewGuid().ToString("N"));
        string outside = Path.Combine(folder, "outside");
        Directory.CreateDirectory(outside);
        string root = TestFactoryRoot.Create(folder);
        string factoryDir = Path.Combine(root, "factory");
        string prs = Path.Combine(factoryDir, "prs");
        string target;
        switch (place)
        {
            case "factory":
                target = Path.Combine(outside, "factory");
                Directory.Move(factoryDir, target);
                Directory.CreateSymbolicLink(factoryDir, target);
                break;
            case "prs":
                target = Path.Combine(outside, "prs");
                Directory.CreateDirectory(target);
                Directory.CreateSymbolicLink(prs, target);
                break;
            case "folder":
                target = Path.Combine(outside, "Alpha-1");
                Directory.CreateDirectory(target);
                Directory.CreateDirectory(prs);
                Directory.CreateSymbolicLink(Path.Combine(prs, "Alpha-1"), target);
                break;
            default:
                target = Path.Combine(outside, "target.json");
                File.WriteAllText(target, "{\"keep\":true}");
                Directory.CreateDirectory(Path.Combine(prs, "Alpha-1"));
                File.CreateSymbolicLink(Path.Combine(prs, "Alpha-1", "request.json"), target);
                break;
        }

        try
        {
            using Rig rig = await Rig.Start(folder: folder, root: root);
            rig.SeedPr("Alpha", 1, Sha);
            string hash = TestFactoryRoot.Hash(outside);

            using HttpResponseMessage response = await rig.Post("review", Body("review", "Alpha", 1, Sha, true));

            await AssertError(response, HttpStatusCode.InternalServerError, "write_failed");
            Assert.Equal(hash, TestFactoryRoot.Hash(outside));
            Assert.Empty(Directory.EnumerateFiles(outside, "request.json", SearchOption.AllDirectories));
            Assert.Null(Assert.Single(rig.Status.Current.Prs).Request);
            if (place == "file")
            {
                Assert.Equal("{\"keep\":true}", File.ReadAllText(target));
                Assert.NotNull(new FileInfo(Path.Combine(prs, "Alpha-1", "request.json")).LinkTarget);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task MissingFolders_AreCreatedAs0700_WithNoTempFileLeft()
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Beta", 12, Sha);
        string prs = Path.Combine(rig.Root, "factory", "prs");
        Assert.False(Directory.Exists(prs));

        using HttpResponseMessage response = await rig.Post("cancel", Body("cancel", "Beta", 12, Sha, false));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["Beta-12"], Directory.GetFileSystemEntries(prs).Select(Path.GetFileName));
        Assert.Equal(["request.json"], Directory.GetFileSystemEntries(Path.Combine(prs, "Beta-12")).Select(Path.GetFileName));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Mode700, File.GetUnixFileMode(prs));
            Assert.Equal(Mode700, File.GetUnixFileMode(Path.Combine(prs, "Beta-12")));
        }
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AFailingWrite_Is500WriteFailed()
    {
        // chmod cannot stop root from writing, so the failure is only made for a normal user.
        if (Environment.UserName == "root")
        {
            return;
        }

        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 1, Sha);
        string folder = Path.Combine(rig.Root, "factory", "prs", "Alpha-1");
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using HttpResponseMessage response = await rig.Post("merge", Body("merge", "Alpha", 1, Sha, false));

            await AssertError(response, HttpStatusCode.InternalServerError, "write_failed");
            Assert.Empty(Directory.GetFileSystemEntries(folder));
            Assert.Empty(rig.Status.Current.Taps);
        }
        finally
        {
            File.SetUnixFileMode(folder, Mode700);
        }
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("a/../../x")]
    [InlineData("../Alpha")]
    [InlineData("Alpha/sub")]
    public void Write_RefusesAFolderNotDirectlyInsidePrs(string project)
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-request-" + Guid.NewGuid().ToString("N"));
        try
        {
            string root = TestFactoryRoot.Create(folder);
            string hash = TestFactoryRoot.Hash(folder);

            bool written = RequestWriter.Write(root, new PrRequest("claude", "review", project, 1, Sha, true));

            Assert.False(written);
            Assert.Equal(hash, TestFactoryRoot.Hash(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- Job 448: writes relative to no-follow folder handles ----------------------------------------

    [NotWindowsFact(SkipReasons.Taps)]
    public void Write_OverAnExisting0644File_LeavesIt0600_WithTheBytes()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-request-" + Guid.NewGuid().ToString("N"));
        try
        {
            string root = TestFactoryRoot.Create(folder);
            string pr = Path.Combine(root, "factory", "prs", "Alpha-2");
            Directory.CreateDirectory(pr);
            string file = Path.Combine(pr, "request.json");
            File.WriteAllText(file, "{\"old\":true}");
            File.SetUnixFileMode(file, Mode600 | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            PrRequest request = new("claude", "merge", "Alpha", 2, Sha, false);

            Assert.True(RequestWriter.Write(root, request));

            Assert.Equal(RequestWriter.FileBytes(request), File.ReadAllBytes(file));
            Assert.Equal(Mode600, File.GetUnixFileMode(file));
            Assert.Equal(["request.json"], Directory.GetFileSystemEntries(pr).Select(Path.GetFileName));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("folder")]
    [InlineData("prs")]
    public async Task AFolderSwappedForALinkMidWrite_WritesOnlyIntoTheOriginalFolder(string place)
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-request-" + Guid.NewGuid().ToString("N"));
        string outside = Path.Combine(folder, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(outside, "Alpha-1"));
        string root = TestFactoryRoot.Create(folder);
        string prs = Path.Combine(root, "factory", "prs");
        string swapped = place == "prs" ? prs : Path.Combine(prs, "Alpha-1");
        string away = Path.Combine(folder, "away");
        string hash = TestFactoryRoot.Hash(outside);
        try
        {
            using Rig rig = await Rig.Start(folder: folder, root: root);
            rig.SeedPr("Alpha", 1, Sha);
            RequestWriter.BeforeStep = step =>
            {
                if (step == "folders-open")
                {
                    Directory.Move(swapped, away);
                    Directory.CreateSymbolicLink(swapped, outside);
                }
            };

            using HttpResponseMessage response = await rig.Post("review", Body("review", "Alpha", 1, Sha, true));
            RequestWriter.BeforeStep = null;

            Assert.Equal(hash, TestFactoryRoot.Hash(outside));
            Assert.Empty(Directory.EnumerateFiles(outside, "request.json", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(outside, "*.tmp", SearchOption.AllDirectories));
            string original = place == "prs" ? Path.Combine(away, "Alpha-1") : away;
            string[] written = [.. Directory.EnumerateFiles(folder, "request.json", SearchOption.AllDirectories)];
            Assert.All(written, file => Assert.StartsWith(original + Path.DirectorySeparatorChar, file, StringComparison.Ordinal));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertRequestFile(Path.Combine(original, "request.json"), "review", Sha, consent: true);
        }
        finally
        {
            RequestWriter.BeforeStep = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AFileLinkedInBeforeTheRename_IsReplaced_AndItsTargetIsUnchanged()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-request-" + Guid.NewGuid().ToString("N"));
        string outside = Path.Combine(folder, "outside");
        Directory.CreateDirectory(outside);
        string target = Path.Combine(outside, "target.json");
        File.WriteAllText(target, "{\"keep\":true}");
        string root = TestFactoryRoot.Create(folder);
        string file = Path.Combine(root, "factory", "prs", "Alpha-1", "request.json");
        try
        {
            using Rig rig = await Rig.Start(folder: folder, root: root);
            rig.SeedPr("Alpha", 1, Sha);
            RequestWriter.BeforeStep = step =>
            {
                if (step == "before-rename")
                {
                    File.CreateSymbolicLink(file, target);
                }
            };

            using HttpResponseMessage response = await rig.Post("review", Body("review", "Alpha", 1, Sha, true));
            RequestWriter.BeforeStep = null;

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("{\"keep\":true}", File.ReadAllText(target));
            Assert.Null(new FileInfo(file).LinkTarget);
            Assert.Equal(Mode600, File.GetUnixFileMode(file));
            Assert.Equal(RequestWriter.FileBytes(new PrRequest("claude", "review", "Alpha", 1, Sha, true)), File.ReadAllBytes(file));
            Assert.Equal(["request.json"], Directory.GetFileSystemEntries(Path.GetDirectoryName(file)!).Select(Path.GetFileName));
        }
        finally
        {
            RequestWriter.BeforeStep = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AFailureAfterTheTempFile_Is500WriteFailed_AndLeavesNoTempFile()
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 1, Sha);
        string pr = Path.Combine(rig.Root, "factory", "prs", "Alpha-1");
        bool reached = false;
        RequestWriter.BeforeStep = step =>
        {
            if (step == "before-rename")
            {
                reached = Directory.EnumerateFiles(pr, ".request.json.*.tmp").Any();
                throw new IOException("SEEDED-HOOK-FAILURE");
            }
        };
        try
        {
            using HttpResponseMessage response = await rig.Post("merge", Body("merge", "Alpha", 1, Sha, false));
            RequestWriter.BeforeStep = null;

            await AssertError(response, HttpStatusCode.InternalServerError, "write_failed");
            Assert.True(reached);
            Assert.Empty(Directory.EnumerateFiles(pr, ".request.json.*.tmp"));
            Assert.Empty(Directory.GetFileSystemEntries(pr));
            Assert.DoesNotContain(rig.Log.Lines, line => line.Contains("SEEDED-HOOK-FAILURE", StringComparison.Ordinal));
        }
        finally
        {
            RequestWriter.BeforeStep = null;
        }
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public void Write_OnAnUnsupportedPlatform_ReturnsFalse_AndWritesNothing()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-request-" + Guid.NewGuid().ToString("N"));
        RequestWriter.PlatformSupportedOverride = false;
        try
        {
            string root = TestFactoryRoot.Create(folder);
            string hash = TestFactoryRoot.Hash(folder);

            bool written = RequestWriter.Write(root, new PrRequest("claude", "review", "Alpha", 1, Sha, true));

            Assert.False(written);
            Assert.False(Directory.Exists(Path.Combine(root, "factory", "prs")));
            Assert.Equal(hash, TestFactoryRoot.Hash(folder));
        }
        finally
        {
            RequestWriter.PlatformSupportedOverride = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- AC-5: status, PollSoon, no untrusted text -----------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [MemberData(nameof(Actions))]
    public async Task Success_SetsTheRequestInTheStatus_AtOnce(string action)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 1, Sha);
        rig.SeedPr("Alpha", 2, Sha);

        using HttpResponseMessage response = await rig.Post(action, Body(action, "Alpha", 1, Sha, true));
        string status = await rig.Client.GetStringAsync("/api/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument document = JsonDocument.Parse(status);
        JsonElement[] prs = [.. document.RootElement.GetProperty("prs").EnumerateArray()];
        Assert.Equal(action, prs[0].GetProperty("request").GetString());
        Assert.Equal(JsonValueKind.Null, prs[1].GetProperty("request").ValueKind);
        Assert.False(File.Exists(rig.CallsFile));
    }

    // --- job 449: one run per tap -----------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [MemberData(nameof(Actions))]
    public async Task Success_StoresTheTap_WithTheClocksTime_AndTheLatestTapWins(string action)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 1, Sha);
        rig.SeedPr("Alpha", 2, Sha);
        rig.Factory.Clock.Advance(TimeSpan.FromMinutes(3));
        DateTimeOffset first = rig.Factory.Clock.GetUtcNow();

        using (HttpResponseMessage response = await rig.Post("review", Body("review", "Alpha", 1, Sha, false)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(new TapStatus { Action = "review", HeadSha = Sha, At = first },
            Assert.Single(rig.Status.Current.Taps, tap => tap.Key == "claude/Alpha-1").Value);
        rig.Factory.Clock.Advance(TimeSpan.FromSeconds(30));
        DateTimeOffset second = rig.Factory.Clock.GetUtcNow();

        using (HttpResponseMessage response = await rig.Post(action, Body(action, "Alpha", 1, Sha, true)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        KeyValuePair<string, TapStatus> tap = Assert.Single(rig.Status.Current.Taps);
        Assert.Equal("claude/Alpha-1", tap.Key);
        Assert.Equal(new TapStatus { Action = action, HeadSha = Sha, At = second }, tap.Value);
        using JsonDocument status = JsonDocument.Parse(await rig.Client.GetStringAsync("/api/status"));
        JsonElement stored = status.RootElement.GetProperty("taps").GetProperty("claude/Alpha-1");
        Assert.Equal(action, stored.GetProperty("action").GetString());
        Assert.Equal(Sha, stored.GetProperty("headSha").GetString());
        Assert.Equal(second, stored.GetProperty("at").GetDateTimeOffset());
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task Success_WhileEnabled_PollsOnceAtOnce()
    {
        using Rig rig = await Rig.Start(enabled: true);
        await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Calls(rig.CallsFile).Count == 1), "the first poll");
        await WatcherRig.WaitFor(
            () => Task.FromResult(rig.Status.Current.RootPolls.TryGetValue(RootKinds.Claude, out DateTimeOffset at)
                && at == rig.Factory.Clock.GetUtcNow()), "the first poll's status");
        Assert.Single(rig.Status.Current.Prs);

        using HttpResponseMessage response = await rig.Post("merge", Body("merge", "Alpha", 1, Sha, false));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Calls(rig.CallsFile).Count >= 2), "the second poll");
        Assert.Equal(2, FakeJobPy.Calls(rig.CallsFile).Count);
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task Responses_AndTheLog_NeverHoldTheTitleOrAuthor()
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 1, Sha);
        List<string> bodies = [];
        foreach ((string action, string body) in new[]
        {
            ("review", Body("review", "Alpha", 1, Sha, true)),
            ("merge", Body("merge", "Alpha", 1, WatcherRig.ShaB, false)),
            ("cancel", Body("cancel", "Alpha", 9, Sha, false)),
            ("review", "{bad"),
        })
        {
            using HttpResponseMessage response = await rig.Post(action, body);
            bodies.Add(await response.Content.ReadAsStringAsync());
        }

        foreach (string text in bodies.Concat(rig.Log.Lines))
        {
            Assert.DoesNotContain(Title, text, StringComparison.Ordinal);
            Assert.DoesNotContain(Author, text, StringComparison.Ordinal);
        }
    }

    // --- AC-7: the token -------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [MemberData(nameof(Actions))]
    public async Task WithoutTheToken_Is401_AndWritesNothing_AndGetIsNoWrite(string action)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 1, Sha);
        using HttpClient anonymous = rig.Factory.CreateClient();

        using HttpResponseMessage post = await anonymous.PostAsync(
            "/api/prs/" + action, new StringContent(Body(action, "Alpha", 1, Sha, true), Encoding.UTF8, "application/json"));
        using HttpResponseMessage get = await rig.Client.GetAsync("/api/prs/" + action);

        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
        Assert.Equal(RoomKitApp.UnauthorizedBody, await post.Content.ReadAsStringAsync());
        Assert.NotEqual(HttpStatusCode.OK, get.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "factory", "prs")));
        Assert.Null(Assert.Single(rig.Status.Current.Prs).Request);
    }

    // --- helpers ---------------------------------------------------------------------------------

    // --- job 504: a refused base -------------------------------------------------------------------

    /// <summary>Job 600: also for a stored refused <c>factory</c> PR (a PR into <c>feature</c>; the base's name is
    /// never kept, only <c>BaseRefused</c>).</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("review", "Alpha")]
    [InlineData("merge", "Alpha")]
    [InlineData("cancel", "Alpha")]
    [InlineData("review", "factory")]
    [InlineData("merge", "factory")]
    [InlineData("cancel", "factory")]
    public async Task RefusedBase_Is409ForReviewAndMerge_WithNothingWritten_ButNotForCancel(string action,
        string project)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr(project, 7, Sha);
        rig.Status.Update(status => status with
        {
            Prs = [.. status.Prs.Select(pr => pr with { BaseRefused = true })],
        });

        using HttpResponseMessage response = await rig.Post(action, Body(action, project, 7, Sha, consent: false));

        if (action == "cancel")
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        else
        {
            await AssertError(response, HttpStatusCode.Conflict, "base_refused");
            Assert.False(Directory.Exists(Path.Combine(rig.Root, "factory", "prs")));
            Assert.Empty(rig.Status.Current.Taps);
        }
    }

    // --- job 560: a release PR merges only on a Merge tap for the head the user saw --------------------

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ReleaseMerge_WithTheShownHead_WritesAMergeRequestForThatHead()
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 7, Sha);
        rig.Status.Update(status => status with { Prs = [.. status.Prs.Select(pr => pr with { Release = true })] });

        using HttpResponseMessage response = await rig.Post("merge", Body("merge", "Alpha", 7, Sha, consent: false));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertRequestFile(Path.Combine(rig.Root, "factory", "prs", "Alpha-7", "request.json"), "merge", Sha, false);
        Assert.Equal("merge", Assert.Single(rig.Status.Current.Prs).Request);
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ReleaseMerge_WithAnotherHead_Is409StaleRequest_AndWritesNothing()
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 7, Sha);
        rig.Status.Update(status => status with { Prs = [.. status.Prs.Select(pr => pr with { Release = true })] });

        using HttpResponseMessage response = await rig.Post(
            "merge", Body("merge", "Alpha", 7, WatcherRig.ShaB, consent: false));

        await AssertError(response, HttpStatusCode.Conflict, "stale_request");
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "factory", "prs")));
        Assert.Empty(rig.Status.Current.Taps);
        Assert.Null(Assert.Single(rig.Status.Current.Prs).Request);
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ReleaseMerge_TappedForHeadA_AfterAPushToB_OffersNoMerge_UntilACleanRoundForB_AndStartsNoRun()
    {
        JsonObject Release(string head, JsonObject? round, string? request)
        {
            JsonObject pr = WatcherRig.Pr("Alpha", 1, head: head, request: request, round: round);
            pr["base"] = "main";
            pr["release"] = true;
            pr["title"] = Title;
            pr["author"] = Author;
            return pr;
        }

        const string B = WatcherRig.ShaB;
        JsonObject settings = new()
        {
            ["quietMinutes"] = 0,
            ["autoReviewTrusted"] = false,
            ["autoMergeTrusted"] = true,
        };
        using Rig rig = await Rig.Start(enabled: true, settings: settings,
            poll: Release(Sha, WatcherRig.Round(1, Sha, current: true, clean: true, commented: true), null));
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Status.Current.RootPolls.ContainsKey(RootKinds.Claude)), "the first poll");
        Assert.Equal(["merge"], TapsOf(await rig.Client.GetStringAsync("/api/prs")));

        // The author pushes B; the next poll shows B with the merge request of the tap for A still in the folder.
        FakeJobPy.SetOutput(rig.Root, "{\"prs\":["
            + Release(B, WatcherRig.Round(1, Sha, current: false, clean: true, commented: true), "merge").ToJsonString()
            + "],\"skipped\":[]}");
        using (HttpResponseMessage response = await rig.Post("merge", Body("merge", "Alpha", 1, Sha, consent: false)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await WatcherRig.WaitFor(
            () => Task.FromResult(rig.Status.Current.Prs is [{ HeadSha: var head }] && head == B), "the poll of head B");
        Assert.Equal(new TapStatus { Action = "merge", HeadSha = Sha, At = rig.Factory.Clock.GetUtcNow() },
            rig.Status.Current.Taps["claude/Alpha-1"]);
        string view = await rig.Client.GetStringAsync("/api/prs");
        using (JsonDocument document = JsonDocument.Parse(view))
        {
            JsonElement pr = Assert.Single(document.RootElement.GetProperty("prs").EnumerateArray());
            Assert.True(pr.GetProperty("release").GetBoolean());
            Assert.True(pr.GetProperty("requestUnused").GetBoolean());
        }

        Assert.DoesNotContain("merge", TapsOf(view));
        Assert.Empty(rig.Runner.Calls);

        // A current clean round for B offers Merge again.
        int polls = FakeJobPy.Calls(rig.CallsFile).Count;
        FakeJobPy.SetOutput(rig.Root, "{\"prs\":["
            + Release(B, WatcherRig.Round(2, B, current: true, clean: true, commented: true), "merge").ToJsonString()
            + "],\"skipped\":[]}");
        rig.Factory.Services.GetRequiredService<Watcher>().PollSoon();
        await WatcherRig.WaitFor(
            () => Task.FromResult(rig.Status.Current.Prs is [{ Round.HeadSha: var round }] && round == B),
            "the poll of B's round");
        Assert.True(FakeJobPy.Calls(rig.CallsFile).Count > polls);
        Assert.Equal(["merge"], TapsOf(await rig.Client.GetStringAsync("/api/prs")));
        Assert.Empty(rig.Runner.Calls);
    }

    // --- job 576: a polled low-nit round of a trusted claude PR merges on its own --------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(true, true, "[]")]
    [InlineData(false, false, "[\"merge\"]")]
    public async Task Get_AfterAPoll_ALowNitRound_ShowsLowNitsOnlyAndMergesAlone_AndOffersNoMerge(bool low,
        bool mergesAlone, string actions)
    {
        JsonObject settings = new()
        {
            ["quietMinutes"] = 0,
            ["autoReviewTrusted"] = false,
            ["autoMergeTrusted"] = true,
        };
        using Rig rig = await Rig.Start(enabled: true, settings: settings, poll: WatcherRig.Pr("Alpha", 1,
            round: WatcherRig.Round(1, Sha, current: true, commented: true, nits: 3, nitsOnly: true, lowNitsOnly: low)));
        await WatcherRig.WaitFor(() => Task.FromResult(rig.Status.Current.RootPolls.ContainsKey(RootKinds.Claude)), "the first poll");

        using JsonDocument document = JsonDocument.Parse(await rig.Client.GetStringAsync("/api/prs"));

        JsonElement pr = Assert.Single(document.RootElement.GetProperty("prs").EnumerateArray());
        JsonElement round = pr.GetProperty("round");
        Assert.True(round.GetProperty("nitsOnly").GetBoolean());
        Assert.Equal(low, round.GetProperty("lowNitsOnly").GetBoolean());
        Assert.Equal(3, round.GetProperty("nits").GetInt32());
        Assert.Equal(mergesAlone, pr.GetProperty("mergesAlone").GetBoolean());
        Assert.Equal(actions, pr.GetProperty("actions").GetRawText());
        Assert.Empty(rig.Runner.Calls);
    }

    // --- job 572: a nit-only round's Merge tap writes the same merge request as a clean one -------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NitOnlyMerge_WithTheShownHead_WritesTheSameMergeRequestAsACleanRound(bool nitsOnly)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 7, Sha);
        rig.Status.Update(status => status with
        {
            Prs = [.. status.Prs.Select(pr => pr with
            {
                Trusted = true,
                Round = new RoundStatus
                {
                    K = 1, HeadSha = Sha, Current = true, Clean = !nitsOnly, Commented = true, Tests = "pass",
                    NitsOnly = nitsOnly, Nits = nitsOnly ? 2 : 0,
                },
            })],
        });

        using HttpResponseMessage response = await rig.Post("merge", Body("merge", "Alpha", 7, Sha, consent: false));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertRequestFile(Path.Combine(rig.Root, "factory", "prs", "Alpha-7", "request.json"), "merge", Sha, false);
        Assert.Equal("merge", Assert.Single(rig.Status.Current.Prs).Request);
        Assert.Empty(rig.Runner.Calls);
    }

    private static string[] TapsOf(string view)
    {
        using JsonDocument document = JsonDocument.Parse(view);
        return [.. Assert.Single(document.RootElement.GetProperty("prs").EnumerateArray())
            .GetProperty("actions").EnumerateArray().Select(action => action.GetString()!)];
    }

    // --- job 573, AC-6: requests stay within their root -------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [MemberData(nameof(Actions))]
    public async Task ClaudeRequest_WritesOnlyUnderTheClaudeRoot_AndTapsOnlyTheClaudePr(string action)
    {
        using Rig rig = await Rig.Start();
        string game = await rig.AddGame();
        rig.SeedPr("factory", 3, Sha, RootKinds.Game);
        rig.SeedPr("factory", 3, Sha);

        using HttpResponseMessage response = await rig.Post(action, Body(action, "factory", 3, Sha, false));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(File.Exists(Path.Combine(rig.Root, "factory", "prs", "factory-3", "request.json")));
        Assert.False(Directory.Exists(Path.Combine(game, "factory", "prs")));
        Status status = rig.Status.Current;
        Assert.Equal(["claude/factory-3"], status.Taps.Keys);
        Assert.Equal(RootKinds.Claude, status.Taps["claude/factory-3"].Root);
        Assert.Equal(action, Assert.Single(status.Prs, pr => pr.Root == RootKinds.Claude).Request);
        Assert.Null(Assert.Single(status.Prs, pr => pr.Root == RootKinds.Game).Request);
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ClaudeRequest_ForAPrOnlyTheGameRootLists_IsUnknown_AndWritesNothing()
    {
        using Rig rig = await Rig.Start();
        string game = await rig.AddGame();
        rig.SeedPr("Alpha", 5, Sha, RootKinds.Game);

        using HttpResponseMessage response = await rig.Post("review", Body("review", "Alpha", 5, Sha, false));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "factory", "prs", "Alpha-5")));
        Assert.False(Directory.Exists(Path.Combine(game, "factory", "prs")));
        Assert.Empty(rig.Status.Current.Taps);
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ClaudeRequest_ForAProjectOnlyTheGameRootHas_IsAnInvalidRequest()
    {
        using Rig rig = await Rig.Start();
        await rig.AddGame();
        rig.SeedPr("Gamma", 2, Sha);

        using HttpResponseMessage response = await rig.Post("review", Body("review", "Gamma", 2, Sha, false));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using JsonDocument answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_request", answer.RootElement.GetProperty("error").GetString());
        Assert.Empty(rig.Status.Current.Taps);
    }

    // --- job 574, AC-7 and AC-8: a game PR's taps work as a claude PR's ---------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("review", true)]
    [InlineData("review", false)]
    [InlineData("merge", false)]
    [InlineData("cancel", false)]
    public async Task GameRequest_WritesTheRequestUnderTheGameRootOnly(string action, bool consent)
    {
        using Rig rig = await Rig.Start();
        string game = await rig.AddGame();
        rig.SeedPr("Kessa", 2, Sha, RootKinds.Game);
        JsonObject body = (JsonObject)JsonNode.Parse(Body(action, "Kessa", 2, Sha, consent))!;
        body["root"] = RootKinds.Game;

        using HttpResponseMessage response = await rig.Post(action, body.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertRequestFile(Path.Combine(game, "factory", "prs", "Kessa-2", "request.json"), action, Sha, consent);
        Assert.False(Directory.Exists(Path.Combine(rig.Root, "factory", "prs")));
        Status status = rig.Status.Current;
        Assert.Equal(["game/Kessa-2"], status.Taps.Keys);
        Assert.Equal(action, Assert.Single(status.Prs).Request);
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public void PrsView_AGamePr_GetsTheSameTapsAndWaitingAsAClaudePr()
    {
        PrStatus pr = new()
        {
            Root = RootKinds.Game,
            Project = "Kessa",
            Number = 2,
            Title = "t",
            Author = "a",
            HeadSha = Sha,
            HeadSeenAt = FakeClock.DefaultNow,
            Trusted = false,
            Waiting = PrWaiting.Unreachable,
        };
        Status status = new()
        {
            Prs = [pr, pr with { Root = RootKinds.Claude, Project = "Alpha" }],
        };
        Settings settings = new();

        JsonObject view = PrsView.Build(status, settings);

        JsonArray prs = view["prs"]!.AsArray();
        JsonObject claude = prs[0]!.AsObject();
        JsonObject gamePr = prs[1]!.AsObject();
        Assert.Equal("claude", claude["root"]!.GetValue<string>());
        Assert.Equal("game", gamePr["root"]!.GetValue<string>());
        Assert.Equal(PrWaiting.Unreachable, gamePr["waiting"]!.GetValue<string>());
        Assert.Equal(claude["waiting"]!.GetValue<string>(), gamePr["waiting"]!.GetValue<string>());
        Assert.NotEmpty(gamePr["actions"]!.AsArray());
        Assert.Equal(claude["actions"]!.ToJsonString(), gamePr["actions"]!.ToJsonString());
    }

    private static string Body(string action, string project, int number, string head, bool consent)
    {
        JsonObject body = new() { ["root"] = "claude", ["project"] = project, ["number"] = number, ["headSha"] = head };
        if (action == "review")
        {
            body["consent"] = consent;
        }

        return body.ToJsonString();
    }

    private static void AssertRequestFile(string file, string action, string head, bool consent)
    {
        byte[] bytes = File.ReadAllBytes(file);
        Assert.True(bytes.Length <= RequestWriter.MaxFileBytes);
        using JsonDocument document = JsonDocument.Parse(bytes);
        Assert.Equal(["action", "headSha", "consent"],
            document.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(action, document.RootElement.GetProperty("action").GetString());
        Assert.Equal(head, document.RootElement.GetProperty("headSha").GetString());
        Assert.Equal(consent, document.RootElement.GetProperty("consent").GetBoolean());
        Assert.Null(new FileInfo(file).LinkTarget);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Mode600, File.GetUnixFileMode(file));
        }
    }

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode code, string error)
    {
        Assert.Equal(code, response.StatusCode);
        Assert.Equal("{\"error\":\"" + error + "\"}", await response.Content.ReadAsStringAsync());
    }

    /// <summary>A host on its own temp folder with a factory root (passed as <c>--FactoryRoot</c> unless
    /// <c>withRoot</c> is off), the fake <c>job.py</c> (its output: PR Alpha-1 at <see cref="Sha"/>), a fake
    /// runner and a log that keeps every line.</summary>
    private sealed class Rig : IDisposable
    {
        private Rig(PrWatchFactory factory, string root, string callsFile)
        {
            Factory = factory;
            Root = root;
            CallsFile = callsFile;
        }

        public PrWatchFactory Factory { get; }

        public string Root { get; }

        public string CallsFile { get; }

        public CapturingLog Log { get; } = new();

        public HttpClient Client { get; private set; } = null!;

        public StatusStore Status => Factory.Services.GetRequiredService<StatusStore>();

        public FakeReviewRunner Runner { get; } = new();

        /// <param name="settings">Adds to or overrides the settings written while <paramref name="enabled"/>.</param>
        /// <param name="poll">The fake poll's first PR (else PR Alpha-1 at <see cref="Sha"/>).</param>
        public static async Task<Rig> Start(bool withRoot = true, bool enabled = false, string? folder = null,
            string? root = null, JsonObject? settings = null, JsonObject? poll = null)
        {
            PrWatchFactory factory = folder is null ? new PrWatchFactory() : new PrWatchFactory(folder, ownsFolder: false);
            string factoryRoot = root ?? TestFactoryRoot.Create(factory.TempFolder);
            string calls = Path.Combine(factory.TempFolder, "poll-calls.jsonl");
            FakeJobPy.Write(factoryRoot, calls);
            JsonObject pr = poll ?? WatcherRig.Pr("Alpha", 1);
            pr["title"] = Title;
            pr["author"] = Author;
            FakeJobPy.SetOutput(factoryRoot, "{\"prs\":[" + pr.ToJsonString() + "],\"skipped\":[]}");
            Rig rig = new(factory, factoryRoot, calls);
            if (withRoot)
            {
                factory.FactoryRoot = factoryRoot;
            }

            if (enabled)
            {
                JsonObject written = new()
                {
                    ["enabled"] = true,
                    ["factoryRoot"] = factoryRoot,
                    ["claudePath"] = TestFactoryRoot.FakeClaude(factory.TempFolder),
                };
                foreach (KeyValuePair<string, JsonNode?> setting in settings ?? [])
                {
                    written[setting.Key] = setting.Value?.DeepClone();
                }

                File.WriteAllText(Path.Combine(factory.CreateDataFolder(), SettingsStore.FileName), written.ToJsonString());
            }

            factory.TestServices = services =>
            {
                services.AddSingleton<IReviewRunner>(rig.Runner);
                services.AddSingleton<ILoggerProvider>(rig.Log);
            };
            rig.Client = factory.CreateTokenClient();
            using HttpResponseMessage health = await rig.Client.GetAsync("/health");
            return rig;
        }

        /// <summary>Adds an open PR to the status as a poll would, with the seeded title and author.</summary>
        public void SeedPr(string project, int number, string head, string root = RootKinds.Claude)
        {
            Status.Update(status => status with
            {
                Prs = [.. status.Prs, new PrStatus
                {
                    Root = root,
                    Project = project,
                    Number = number,
                    Title = Title,
                    Author = Author,
                    HeadSha = head,
                    HeadSeenAt = Factory.Clock.GetUtcNow(),
                    Trusted = false,
                }],
            });
        }

        /// <summary>Sets <c>roots.game.path</c> to a new game root (projects Gamma and Alpha) and returns it.</summary>
        public Task<string> AddGame()
        {
            string game = TestFactoryRoot.CreateGame(Factory.TempFolder);
            FakeJobPy.Write(game, Path.Combine(Factory.TempFolder, "game-calls.jsonl"));
            JsonObject change = new()
            {
                ["roots"] = new JsonObject { ["game"] = new JsonObject { ["path"] = game } },
            };
            // No page may name a path, so this goes to the store itself.
            using JsonDocument body = JsonDocument.Parse(change.ToJsonString());
            Assert.NotNull(Factory.Services.GetRequiredService<SettingsStore>().Change(body.RootElement).Saved);
            return Task.FromResult(game);
        }

        public Task<HttpResponseMessage> Post(string action, string body)
        {
            return Client.PostAsync("/api/prs/" + action, new StringContent(body, Encoding.UTF8, "application/json"));
        }

        public void Dispose()
        {
            Client?.Dispose();
            Factory.Dispose();
        }
    }

    /// <summary>A logger provider that keeps every formatted line (and exception text) of the host.</summary>
    internal sealed class CapturingLog : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> lines = new();

        public IReadOnlyCollection<string> Lines => lines;

        public ILogger CreateLogger(string categoryName)
        {
            return new Logger(lines);
        }

        public void Dispose()
        {
        }

        private sealed class Logger : ILogger
        {
            private readonly ConcurrentQueue<string> lines;

            public Logger(ConcurrentQueue<string> lines)
            {
                this.lines = lines;
            }

            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return true;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lines.Enqueue(formatter(state, exception) + " " + exception);
            }
        }
    }
}
