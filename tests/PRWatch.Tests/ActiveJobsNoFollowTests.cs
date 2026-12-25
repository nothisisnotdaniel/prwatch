using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace PRWatch.Tests;

/// <summary>The jobs check reads each <c>factory/jobs/&lt;id&gt;/state.json</c> with every path component below
/// the root opened no-follow (story 898): a job folder or the <c>factory/jobs</c> folder swapped for a link
/// between the listing and the read (through the test-only <see cref="Watcher.BeforeJobRead"/> hook) is not
/// followed. The gate fails closed (story 095): such a job, a linked <c>state.json</c> and one that is not a
/// regular file or is over 64 KiB make every allowed project of the root busy, without blocking the poll. Each test
/// has its own rig and temp folder; the hook acts only on its own rig's root, so polls of other tests running at
/// the same time pass through, and it is reset to null in <c>finally</c>.</summary>
[Collection("ActiveJobsHook")]
public sealed class ActiveJobsNoFollowTests
{
    private const string ActiveAlpha = "{\"project\":\"Alpha\",\"stage\":\"build\"}";

    /// <summary>Planted in the files the gate must not read, so a test can check none of it is stored.</summary>
    private const string Marker = "marker-954-planted";

    private const string DoneBeta = "{\"project\":\"Beta\",\"stage\":\"done\",\"note\":\"" + Marker + "\"}";

    /// <summary><c>0600</c>.</summary>
    private const int FifoMode = 384;

    private static readonly SkipStatus AlphaActive = new() { Project = "Alpha", Reason = SkipStatus.JobActive };

    // --- AC-2: a normal active job still skips its project ---------------------------------------

    [Fact]
    public async Task ActiveJob_WithoutASwap_SkipsItsProject()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Job("1-a", ActiveAlpha);
        rig.Output([WatcherRig.Pr("Alpha", 1)]);

        await rig.Poll();

        Assert.Contains(AlphaActive, rig.Status.Current.Skipped);
        Assert.Empty(rig.Runner.Calls);
    }

    // --- 954 AC-3: a readable job that is not active lets the PR start -----------------------------

    [Fact]
    public async Task DoneJob_LetsThePrStart()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"done\"}");
        rig.Output([WatcherRig.Pr("Alpha", 1)]);

        await rig.Poll();

        AssertStarted(rig);
    }

    // --- 954 AC-5: the job folder swapped for a link after the listing fails closed -----------------

    [Fact]
    public async Task JobFolder_SwappedForALinkAfterTheListing_FailsClosed()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"done\"}");
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        string outside = Path.Combine(rig.Folder, "outside-job");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "state.json"), DoneBeta);
        string job = Path.Combine(rig.Root, "factory", "jobs", "1-a");
        int calls = 0;
        Watcher.BeforeJobRead = (root, id) =>
        {
            if (root == rig.Root && id == "1-a")
            {
                calls++;
                Directory.Move(job, Path.Combine(rig.Folder, "job-aside"));
                Directory.CreateSymbolicLink(job, outside);
            }
        };
        try
        {
            await rig.Poll();
        }
        finally
        {
            Watcher.BeforeJobRead = null;
        }

        Assert.Equal(1, calls);
        Assert.NotNull(new DirectoryInfo(job).LinkTarget);
        AssertBusy(rig);
    }

    // --- 954 AC-5, AC-6: the factory/jobs folder swapped for a link after the listing fails closed ---

    [Fact]
    public async Task JobsFolder_SwappedForALinkAfterTheListing_FailsClosed()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"done\"}");
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        string copy = Path.Combine(rig.Folder, "outside-jobs");
        Directory.CreateDirectory(Path.Combine(copy, "1-a"));
        File.WriteAllText(Path.Combine(copy, "1-a", "state.json"), DoneBeta);
        string jobs = Path.Combine(rig.Root, "factory", "jobs");
        int calls = 0;
        Watcher.BeforeJobRead = (root, id) =>
        {
            if (root == rig.Root && id == "1-a")
            {
                calls++;
                Directory.Move(jobs, Path.Combine(rig.Folder, "jobs-aside"));
                Directory.CreateSymbolicLink(jobs, copy);
            }
        };
        try
        {
            await rig.Poll();
        }
        finally
        {
            Watcher.BeforeJobRead = null;
        }

        Assert.Equal(1, calls);
        Assert.NotNull(new DirectoryInfo(jobs).LinkTarget);
        AssertBusy(rig);
    }

    // --- 954 AC-1: a linked state.json makes the project busy, whatever its target says -------------

    [Theory]
    [InlineData("active-alpha")]
    [InlineData("done-beta")]
    public async Task StateJson_ALink_FailsClosed(string target)
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        string outside = Path.Combine(rig.Folder, "outside-state.json");
        File.WriteAllText(outside, target == "active-alpha" ? ActiveAlpha : DoneBeta);
        string folder = Path.Combine(rig.Root, "factory", "jobs", "1-a");
        Directory.CreateDirectory(folder);
        File.CreateSymbolicLink(Path.Combine(folder, "state.json"), outside);

        await rig.Poll();

        AssertBusy(rig);
    }

    // --- 954 AC-2, AC-5: an unreadable state.json makes the project busy -----------------------------

    [Theory]
    [InlineData("fifo")]
    [InlineData("folder")]
    [InlineData("dangling-link")]
    [InlineData("too-large")]
    public async Task StateJson_Unreadable_FailsClosed(string kind)
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        Unreadable(rig.Root, "9-f", kind);

        await rig.Poll();

        AssertBusy(rig);
    }

    // --- 954 AC-5: a job folder listed as a link fails closed ----------------------------------------

    [Fact]
    public async Task JobFolder_ListedAsALink_FailsClosed()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        string outside = Path.Combine(rig.Folder, "outside-job");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "state.json"), DoneBeta);
        Directory.CreateDirectory(Path.Combine(rig.Root, "factory", "jobs"));
        Directory.CreateSymbolicLink(Path.Combine(rig.Root, "factory", "jobs", "8-link"), outside);

        await rig.Poll();

        AssertBusy(rig);
    }

    // --- 954 AC-6: a linked factory/jobs folder fails closed, a missing one makes nothing active ------

    [Fact]
    public async Task JobsFolder_ALink_FailsClosed()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        string jobs = Path.Combine(rig.Root, "factory", "jobs");
        if (Directory.Exists(jobs))
        {
            Directory.Delete(jobs, recursive: true);
        }

        string outside = Path.Combine(rig.Folder, "outside-jobs");
        Directory.CreateDirectory(Path.Combine(outside, "1-a"));
        File.WriteAllText(Path.Combine(outside, "1-a", "state.json"), DoneBeta);
        Directory.CreateSymbolicLink(jobs, outside);

        await rig.Poll();

        AssertBusy(rig);
    }

    [Fact]
    public async Task JobsFolder_Missing_MakesNothingActive()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        string jobs = Path.Combine(rig.Root, "factory", "jobs");
        if (Directory.Exists(jobs))
        {
            Directory.Delete(jobs, recursive: true);
        }

        await rig.Poll();

        AssertStarted(rig);
    }

    // --- 954 AC-7: a job folder with no state.json stays ignored --------------------------------------

    [Fact]
    public async Task JobFolder_WithoutStateJson_IsIgnored()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        Directory.CreateDirectory(Path.Combine(rig.Root, "factory", "jobs", "9-empty"));

        await rig.Poll();

        AssertStarted(rig);
    }

    // --- 954 AC-5: a pr project with an unreadable job keeps its PRs but starts no release PR ---------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrProject_WithAnUnreadableJob_StartsOnlyItsNormalPrs(bool release)
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Projects("{\"Alpha\":{\"merge\":\"pr\"}}");
        Unreadable(rig.Root, "9-f", "dangling-link");
        JsonObject pr = WatcherRig.Pr("Alpha", 1);
        if (release)
        {
            pr["release"] = true;
        }

        rig.Output([pr]);

        await rig.Poll();

        Assert.NotNull(rig.Status.Current.LastPoll);
        Assert.DoesNotContain(AlphaActive, rig.Status.Current.Skipped);
        if (release)
        {
            Assert.Empty(rig.Runner.Calls);
            Assert.Null(rig.Status.Current.Pick);
        }
        else
        {
            ReviewPick call = Assert.Single(rig.Runner.Calls);
            Assert.Equal(("Alpha", 1), (call.Project, call.Number));
        }
    }

    // --- 954 AC-8: fail closed acts per root ----------------------------------------------------------

    [Fact]
    public async Task UnreadableJob_InTheGameRoot_LeavesTheClaudeRootAlone()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.AddGame();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.GameOutput([]);
        Unreadable(rig.GameRoot, "9-g", "fifo");

        await rig.Poll();

        Assert.Empty(rig.Status.Current.RootErrors);
        Assert.Contains(new SkipStatus { Root = "game", Project = "factory", Reason = SkipStatus.JobActive },
            rig.Status.Current.Skipped);
        Assert.DoesNotContain(rig.Status.Current.Skipped,
            skip => skip.Root == "claude" && skip.Reason == SkipStatus.JobActive);
        ReviewPick call = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("claude", "Alpha", 1), (call.Root, call.Project, call.Number));
    }

    [Fact]
    public async Task UnreadableJob_InTheClaudeRoot_LeavesTheGameRootAlone()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.AddGame();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.GameOutput([WatcherRig.Pr("factory", 1, head: WatcherRig.ShaB)]);
        Unreadable(rig.Root, "9-f", "fifo");

        await rig.Poll();

        Assert.Empty(rig.Status.Current.RootErrors);
        Assert.Contains(AlphaActive, rig.Status.Current.Skipped);
        Assert.DoesNotContain(rig.Status.Current.Skipped,
            skip => skip.Root == "game" && skip.Reason == SkipStatus.JobActive);
        ReviewPick call = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("game", "factory", 1), (call.Root, call.Project, call.Number));
    }

    // --- 954 round 3: a folder that cannot be searched or listed fails closed ------------------------

    [Theory]
    [InlineData("job-folder")]
    [InlineData("jobs-folder")]
    public async Task Folder_WithoutPermissions_FailsClosed(string which)
    {
        if (!FolderHandleWriter.IsSupported || OperatingSystem.IsWindows() || Geteuid() == 0)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Job("1-a", "{\"project\":\"Beta\",\"stage\":\"done\"}");
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        string jobs = Path.Combine(rig.Root, "factory", "jobs");
        string locked = which == "job-folder" ? Path.Combine(jobs, "1-a") : jobs;
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            await rig.Poll();
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        AssertBusy(rig);
    }

    /// <summary>Puts an unreadable <c>factory/jobs/&lt;id&gt;/state.json</c> into <paramref name="root"/>: a FIFO, a
    /// folder, a dangling link or a 70 KiB file naming Alpha active, with <see cref="Marker"/> in it.</summary>
    private static void Unreadable(string root, string id, string kind)
    {
        string folder = Path.Combine(root, "factory", "jobs", id);
        Directory.CreateDirectory(folder);
        string state = Path.Combine(folder, "state.json");
        switch (kind)
        {
            case "fifo":
                Assert.Equal(0, Mkfifo(state, FifoMode));
                break;
            case "folder":
                Directory.CreateDirectory(state);
                break;
            case "dangling-link":
                File.CreateSymbolicLink(state, Path.Combine(root, "no-such-state.json"));
                break;
            default:
                File.WriteAllText(state, "{\"project\":\"Beta\",\"stage\":\"done\",\"note\":\"" + Marker
                    + "\",\"pad\":\"" + new string('x', 70 * 1024) + "\"}");
                break;
        }
    }

    /// <summary>The poll completed, Alpha is skipped as <c>job_active</c>, nothing starts and no file text
    /// reached the status file.</summary>
    private static void AssertBusy(WatcherRig rig)
    {
        Assert.NotNull(rig.Status.Current.LastPoll);
        Assert.Empty(rig.Status.Current.RootErrors);
        Assert.Contains(AlphaActive, rig.Status.Current.Skipped);
        Assert.Empty(rig.Runner.Calls);
        Assert.Null(rig.Status.Current.Pick);
        Assert.DoesNotContain(Marker, File.ReadAllText(rig.Status.Path), StringComparison.Ordinal);
    }

    /// <summary>The poll completed with no <c>job_active</c> skip and Alpha's PR 1 started.</summary>
    private static void AssertStarted(WatcherRig rig)
    {
        Assert.NotNull(rig.Status.Current.LastPoll);
        Assert.DoesNotContain(rig.Status.Current.Skipped, skip => skip.Reason == SkipStatus.JobActive);
        ReviewPick call = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("Alpha", 1), (call.Project, call.Number));
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint Geteuid();

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
}
