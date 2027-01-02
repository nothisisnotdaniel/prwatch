using System.Runtime.Versioning;
using System.Text;

namespace PRWatch.Tests;

/// <summary>The machine's GUID in <c>machine-id</c> (job 1141): calls that overlap get the same one, and a file that
/// can't be used stays as it is.</summary>
public sealed class MachineIdTests : IDisposable
{
    private const string Valid = "3f2a91bc-0d4e-4c5b-8a69-7e1f20d3b4c5\n";

    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-machine-id-").FullName;

    private string Data => Path.Combine(folder, "PRWatch");

    private string IdFile => Path.Combine(Data, MachineId.FileName);

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    // --- AC-1 to AC-3: calls that overlap --------------------------------------------------------------

    /// <summary>The first call is held between making the empty file and writing its content, until the second one waits
    /// or has ended. What the hold saw is judged after both calls.</summary>
    [Fact]
    public void ACallWhileTheFileIsBeingMade_WaitsForItsContent()
    {
        // Makes a file and reads it once, so that nothing of the first use lets the second call wait.
        string other = Path.Combine(folder, "other");
        Assert.NotNull(MachineId.ReadOrMake(other));
        Assert.NotNull(MachineId.ReadOrMake(other));

        Guid? second = null;
        Thread? atTheCall = null;
        Thread thread = new(() =>
        {
            Volatile.Write(ref atTheCall, Thread.CurrentThread);
            second = MachineId.ReadOrMake(Data);
        })
        {
            IsBackground = true,
        };
        bool madeEmpty = false;
        bool settled = false;
        bool ended = false;

        Guid? first = MachineId.ReadOrMake(Data, (path, name, bytes) =>
        {
            madeEmpty = PrivateFolder.Create(path, name, []);
            thread.Start();
            settled = SpinWait.SpinUntil(
                () => !thread.IsAlive
                    || (Volatile.Read(ref atTheCall)?.ThreadState.HasFlag(ThreadState.WaitSleepJoin) ?? false),
                WatcherRig.Bound);
            ended = !thread.IsAlive;
            return PrivateFolder.Replace(path, name, bytes);
        });

        Assert.True(thread.Join(WatcherRig.Bound), "the second call never ended");
        Assert.True(madeEmpty);
        Assert.True(settled, "the second call neither waited nor ended");
        Assert.False(ended, "the second call ended while the file was still empty");
        Assert.NotNull(first);
        Assert.Equal(first, second);
        Assert.Equal(first, IdInTheFile());
    }

    [Fact]
    public void ManyCallsAtOnce_GiveOneGuid()
    {
        const int Calls = 16;
        Guid?[] ids = new Guid?[Calls];
        using Barrier start = new(Calls);
        Thread[] threads = [.. Enumerable.Range(0, Calls).Select(index => new Thread(() =>
        {
            if (start.SignalAndWait(WatcherRig.Bound))
            {
                ids[index] = MachineId.ReadOrMake(Data);
            }
        })
        {
            IsBackground = true,
        })];

        Array.ForEach(threads, thread => thread.Start());

        Assert.All(threads, thread => Assert.True(thread.Join(WatcherRig.Bound), "a call never ended"));
        Guid inFile = IdInTheFile();
        Assert.All(ids, id => Assert.Equal(inFile, id));
    }

    // --- AC-4 and AC-5: files that can't be used -------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("3f2a91bc-0d4e-4c")]
    [InlineData("not a GUID\n")]
    [InlineData("00000000-0000-0000-0000-000000000000\n")]
    public void ADamagedFile_GivesNothingAndStays(string content)
    {
        byte[] before = Encoding.ASCII.GetBytes(content);
        Assert.True(PrivateFolder.MakeOrCheck(Data));
        Assert.True(PrivateFolder.Create(Data, MachineId.FileName, before));

        Assert.Null(MachineId.ReadOrMake(Data));
        Assert.Null(MachineId.ReadOrMake(Data));

        Assert.Equal(before, File.ReadAllBytes(IdFile));
    }

    /// <summary>The content is a valid GUID each time, so only the link or the mode is the reason.</summary>
    [NotWindowsTheory(SkipReasons.UnixFiles)]
    [InlineData("link")]
    [InlineData("file 0644")]
    [InlineData("file 0400")]
    [InlineData("folder 0755")]
    [UnsupportedOSPlatform("windows")]
    public void AFileOrFolderThatFailsItsCheck_GivesNothingAndStays(string wrong)
    {
        const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.True(PrivateFolder.MakeOrCheck(Data));
        Assert.True(PrivateFolder.Create(Data, MachineId.FileName, Encoding.ASCII.GetBytes(Valid)));
        Assert.Equal(Guid.Parse(Valid), MachineId.ReadOrMake(Data));
        string target = Path.Combine(folder, "target");
        switch (wrong)
        {
            case "link":
                File.Move(IdFile, target);
                File.CreateSymbolicLink(IdFile, target);
                break;
            case "file 0644":
                File.SetUnixFileMode(IdFile, PrivateFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                break;
            case "file 0400":
                File.SetUnixFileMode(IdFile, UnixFileMode.UserRead);
                break;
            default:
                File.SetUnixFileMode(Data, PrivateFile | UnixFileMode.UserExecute | UnixFileMode.GroupRead
                    | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                break;
        }

        UnixFileMode fileMode = File.GetUnixFileMode(IdFile);
        UnixFileMode folderMode = File.GetUnixFileMode(Data);

        Assert.Null(MachineId.ReadOrMake(Data));
        Assert.Null(MachineId.ReadOrMake(Data));

        Assert.Equal(Valid, File.ReadAllText(IdFile));
        Assert.Equal(wrong == "link" ? target : null, new FileInfo(IdFile).LinkTarget);
        Assert.Equal(fileMode, File.GetUnixFileMode(IdFile));
        Assert.Equal(folderMode, File.GetUnixFileMode(Data));
    }

    // --- helpers -----------------------------------------------------------------------------------

    private Guid IdInTheFile()
    {
        return Guid.ParseExact(File.ReadAllText(IdFile).TrimEnd('\n'), "D");
    }
}
