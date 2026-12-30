namespace PRWatch.Tests;

/// <summary>The jobs gate fails closed (story 095) when listing <c>factory/jobs</c> throws (story 103): a job-folder
/// lister passed to the watcher's internal constructor (through <see cref="WatcherRig"/>) throws
/// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>, and every allowed project of the root is
/// skipped as <c>job_active</c>, without failing the poll or storing the exception's text. The lister belongs to
/// each watcher, so these tests share no static hook; each has its own rig and temp folder.</summary>
public sealed class ActiveJobsListerTests
{
    /// <summary>Planted in the exception message, so a test can check none of it is stored.</summary>
    private const string Marker = "marker-103-planted";

    public static TheoryData<string> Failures => new() { nameof(IOException), nameof(UnauthorizedAccessException) };

    // --- AC-1, AC-2, AC-4: a listing that throws makes every allowed project busy -------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [MemberData(nameof(Failures))]
    public async Task Listing_Throws_SkipsEveryAllowedProject(string failure)
    {
        List<string> listed = [];
        using WatcherRig rig = new(listJobs: jobs =>
        {
            listed.Add(jobs.FullName);
            throw Failure(failure);
        });
        Directory.CreateDirectory(Path.Combine(rig.Root, "factory", "jobs"));
        rig.Output([WatcherRig.Pr("Alpha", 1), WatcherRig.Pr("Beta", 2)]);

        await rig.Poll();

        Status current = rig.Status.Current;
        foreach (string project in new[] { "Alpha", "Beta", "factory" })
        {
            Assert.Contains(
                new SkipStatus { Root = RootKinds.Claude, Project = project, Reason = SkipStatus.JobActive },
                current.Skipped);
        }

        Assert.Empty(rig.Runner.Calls);
        Assert.Null(current.Pick);
        Assert.NotNull(current.LastPoll);
        Assert.Empty(current.RootErrors);
        Assert.NotEmpty(listed);
        Assert.All(listed, folder => Assert.Equal(
            Path.GetFullPath(Path.Combine(rig.Root, "factory", "jobs")), Path.GetFullPath(folder)));
        Assert.DoesNotContain(Marker, File.ReadAllText(rig.Status.Path), StringComparison.Ordinal);
    }

    // --- AC-5: a lister that lists the real folders behaves as the default one -----------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Lister_ListingTheRealFolders_LetsADoneJobsPrStart()
    {
        using WatcherRig rig = new(listJobs: jobs => jobs.EnumerateDirectories());
        rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"done\"}");
        rig.Output([WatcherRig.Pr("Alpha", 1)]);

        await rig.Poll();

        Assert.NotNull(rig.Status.Current.LastPoll);
        Assert.DoesNotContain(rig.Status.Current.Skipped, skip => skip.Reason == SkipStatus.JobActive);
        ReviewPick call = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("Alpha", 1), (call.Project, call.Number));
    }

    private static Exception Failure(string failure)
    {
        return failure == nameof(IOException)
            ? new IOException("listing failed " + Marker)
            : new UnauthorizedAccessException("listing denied " + Marker);
    }
}
