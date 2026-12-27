using System.Runtime.InteropServices;
using System.Text;

namespace PRWatch.Tests;

/// <summary>The no-follow reader checks the opened descriptor with <c>fstat</c> (story 057): a FIFO or a folder
/// swapped in between the name check and the open (through the test-only
/// <see cref="FolderHandleWriter.BeforeOpen"/> hook) is refused for the update lock marker and a PR's
/// <c>state.json</c>. Each test has its own temp folder; the hook acts only on that test's own file, so reads of
/// other tests running at the same time pass through, and it is reset to null in <c>finally</c>.</summary>
[Collection("ReadNoFollowHook")]
public sealed class ReadNoFollowTests
{
    private const string Head = WatcherRig.ShaA;

    private const string Folder = "Alpha-1";

    private const string Waiting = "{\"requests\":[],\"rounds\":[{\"headSha\":\"" + Head + "\",\"trusted\":false}]}";

    /// <summary><c>0600</c>.</summary>
    private const int FifoMode = 384;

    public static TheoryData<string> Swaps => new() { "fifo", "folder" };

    // --- AC-1, AC-2, AC-6: the update lock reader ------------------------------------------------

    [Theory]
    [MemberData(nameof(Swaps))]
    public void UpdateLockMarker_SwappedBetweenCheckAndOpen_IsRefused(string swap)
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        string folder = NewFolder();
        try
        {
            UpdateLock updateLock = new(folder);
            Assert.True(updateLock.TryAcquire());
            Assert.Equal(LockHolder.Run, updateLock.Holder());
            string marker = updateLock.MarkerPath;
            int calls = 0;
            FolderHandleWriter.BeforeOpen = path =>
            {
                if (path == marker)
                {
                    calls++;
                    SwapIn(marker, swap);
                }
            };

            Assert.Null(FolderHandleWriter.ReadNoFollow(updateLock.Path, UpdateLock.MarkerName,
                UpdateLock.MaxMarkerBytes));
            Assert.Equal(1, calls);

            RemoveSwapped(marker, swap);
            File.WriteAllBytes(marker, UpdateLock.OwnMarker());
            Assert.Equal(LockHolder.Run, updateLock.Holder());

            Assert.False(updateLock.Release());
            Assert.Equal(2, calls);
            AssertSwappedThere(marker, swap);
        }
        finally
        {
            FolderHandleWriter.BeforeOpen = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- AC-1, AC-2, AC-6: the state.json reader -------------------------------------------------

    [Theory]
    [MemberData(nameof(Swaps))]
    public void StateJson_SwappedBetweenCheckAndOpen_IsRefused(string swap)
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        string folder = NewFolder();
        try
        {
            string root = Path.Combine(folder, "root");
            string prFolder = Path.Combine(root, "factory", "prs", Folder);
            Directory.CreateDirectory(prFolder);
            string file = Path.Combine(prFolder, "state.json");
            File.WriteAllText(file, Waiting);
            Assert.True(RunVerdicts.IsStoppedOnPurpose(root, Folder, Run()));

            int calls = 0;
            FolderHandleWriter.BeforeOpen = path =>
            {
                if (path == file)
                {
                    calls++;
                    SwapIn(file, swap);
                }
            };

            Assert.Null(FolderHandleWriter.ReadNoFollow(root, ["factory", "prs", Folder], "state.json",
                RunVerdicts.MaxStateBytes));
            Assert.Equal(1, calls);

            RemoveSwapped(file, swap);
            File.WriteAllText(file, Waiting);

            Assert.False(RunVerdicts.IsStoppedOnPurpose(root, Folder, Run()));
            Assert.Equal(2, calls);
            AssertSwappedThere(file, swap);
        }
        finally
        {
            FolderHandleWriter.BeforeOpen = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- AC-5: a name that is no regular file is never opened ------------------------------------

    [Fact]
    public void FifoAtTheNameBeforeTheCheck_IsRefused_WithoutCallingTheHook()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        string folder = NewFolder();
        try
        {
            string file = Path.Combine(folder, "state.json");
            Assert.Equal(0, Mkfifo(file, FifoMode));
            int calls = 0;
            FolderHandleWriter.BeforeOpen = path =>
            {
                if (path == file)
                {
                    calls++;
                }
            };

            Assert.Null(FolderHandleWriter.ReadNoFollow(folder, "state.json", RunVerdicts.MaxStateBytes));
            Assert.Null(FolderHandleWriter.ReadNoFollow(Path.GetDirectoryName(folder)!, [Path.GetFileName(folder)],
                "state.json", RunVerdicts.MaxStateBytes));
            Assert.Equal(0, calls);
        }
        finally
        {
            FolderHandleWriter.BeforeOpen = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- AC-7: with the hook null a regular file reads as before ----------------------------------

    [Fact]
    public void RegularFile_WithTheHookNull_ReadsTheSameBytes_CappedAtMaxPlusOne()
    {
        if (!FolderHandleWriter.IsSupported)
        {
            return;
        }

        string folder = NewFolder();
        try
        {
            Assert.Null(FolderHandleWriter.BeforeOpen);
            const int Max = 16;
            byte[] bytes = Encoding.ASCII.GetBytes(new string('a', Max + 5));
            File.WriteAllBytes(Path.Combine(folder, "long"), bytes);
            byte[] small = Encoding.ASCII.GetBytes("small");
            File.WriteAllBytes(Path.Combine(folder, "small"), small);

            Assert.Equal(bytes[..(Max + 1)], FolderHandleWriter.ReadNoFollow(folder, "long", Max));
            Assert.Equal(small, FolderHandleWriter.ReadNoFollow(folder, "small", Max));
            Assert.Equal(small, FolderHandleWriter.ReadNoFollow(Path.GetDirectoryName(folder)!,
                [Path.GetFileName(folder)], "small", Max));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string NewFolder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-readnofollow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void SwapIn(string path, string swap)
    {
        File.Delete(path);
        if (swap == "fifo")
        {
            Assert.Equal(0, Mkfifo(path, FifoMode));
        }
        else
        {
            Directory.CreateDirectory(path);
        }
    }

    private static void RemoveSwapped(string path, string swap)
    {
        if (swap == "fifo")
        {
            File.Delete(path);
        }
        else
        {
            Directory.Delete(path);
        }
    }

    private static void AssertSwappedThere(string path, string swap)
    {
        if (swap == "fifo")
        {
            Assert.True(File.Exists(path));
            Assert.False(Directory.Exists(path));
        }
        else
        {
            Assert.True(Directory.Exists(path));
        }
    }

    private static RunStatus Run()
    {
        DateTimeOffset now = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
        return new RunStatus
        {
            HeadSha = Head,
            StartedAt = now.AddMinutes(-10),
            EndedAt = now.AddMinutes(-2),
            ExitCode = 0,
            Result = RunStatus.Ok,
        };
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int Mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
}
