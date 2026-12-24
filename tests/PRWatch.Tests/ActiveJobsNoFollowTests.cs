using System.Runtime.InteropServices;

namespace PRWatch.Tests;

/// <summary>The jobs check reads each <c>factory/jobs/&lt;id&gt;/state.json</c> with every path component below
/// the root opened no-follow (story 898): a job folder or the <c>factory/jobs</c> folder swapped for a link
/// between the listing and the read (through the test-only <see cref="Watcher.BeforeJobRead"/> hook) is not
/// followed, and a <c>state.json</c> that is not a regular file is ignored without blocking the poll. Each test
/// has its own rig and temp folder; the hook acts only on its own rig's root, so polls of other tests running at
/// the same time pass through, and it is reset to null in <c>finally</c>.</summary>
[Collection("ActiveJobsHook")]
public sealed class ActiveJobsNoFollowTests
{
    private const string ActiveAlpha = "{\"project\":\"Alpha\",\"stage\":\"build\"}";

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

    // --- AC-2, AC-4: the job folder swapped for a link after the listing -------------------------

    [Fact]
    public async Task JobFolder_SwappedForALinkAfterTheListing_IsIgnored()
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
        File.WriteAllText(Path.Combine(outside, "state.json"), ActiveAlpha);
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
        Assert.DoesNotContain(AlphaActive, rig.Status.Current.Skipped);
        Assert.DoesNotContain(rig.Status.Current.Skipped, skip => skip.Reason == SkipStatus.JobActive);
    }

    // --- AC-2, AC-5: the factory/jobs folder swapped for a link after the listing ----------------

    [Fact]
    public async Task JobsFolder_SwappedForALinkAfterTheListing_IsIgnored()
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
        File.WriteAllText(Path.Combine(copy, "1-a", "state.json"), ActiveAlpha);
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
        Assert.DoesNotContain(rig.Status.Current.Skipped, skip => skip.Reason == SkipStatus.JobActive);
    }

    // --- AC-7: a state.json that is not a regular file -------------------------------------------

    [Theory]
    [InlineData("fifo")]
    [InlineData("folder")]
    public async Task StateJson_NotARegularFile_IsIgnoredWithoutBlocking(string kind)
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        string folder = Path.Combine(rig.Root, "factory", "jobs", "9-f");
        Directory.CreateDirectory(folder);
        string state = Path.Combine(folder, "state.json");
        if (kind == "fifo")
        {
            Assert.Equal(0, Mkfifo(state, FifoMode));
        }
        else
        {
            Directory.CreateDirectory(state);
        }

        await rig.Poll();

        Assert.NotNull(rig.Status.Current.LastPoll);
        Assert.DoesNotContain(rig.Status.Current.Skipped, skip => skip.Reason == SkipStatus.JobActive);
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
}
