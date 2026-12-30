using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PRWatch.Tests;

/// <summary>The files of the data folder and of a factory root on Windows itself (job 1107): who may open them, and that
/// a link in place of one is refused with its target untouched. Owner and access list are read here with .NET's own
/// calls, not with <see cref="WindowsFiles"/>.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsFilesTests : IDisposable
{
    private const string Old = "{\"old\":1}";

    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-files-").FullName;

    private string Data => Path.Combine(folder, "PRWatch");

    public void Dispose()
    {
        // A junction in the folder is removed as a junction, its target is in the folder too.
        Directory.Delete(folder, recursive: true);
    }

    // --- AC-11: owner and access ---------------------------------------------------------------------

    /// <summary>Whichever of the worker and <c>paths</c> comes first makes the folder and its files private;
    /// <see cref="WindowsTwoProgramsTests"/> has the page server.</summary>
    [WindowsTheory]
    [InlineData("worker")]
    [InlineData("paths")]
    public void TheFirstCreator_MakesFolderAndFilesPrivate(string creator)
    {
        if (creator == "worker")
        {
            _ = new StatusStore(Data, TimeProvider.System).RecordError(StatusError.GitMissing);
        }
        else
        {
            string root = TestFactoryRoot.Create(folder);
            using StringReader input = new("y\n");
            using StringWriter output = new();
            int code = new PathsCommand(input, output, TimeProvider.System).Run(
                ["paths", "--claude-root", root, "--TokenFile", Path.Combine(Data, "access-token")]);
            Assert.True(code == 0, output.ToString());
        }

        Assert.NotEmpty(Directory.GetFiles(Data));
        AssertPrivate(Data);
    }

    [WindowsFact]
    public void AFileOpenToOthers_IsNeitherReadNorReplacedNorRepaired()
    {
        string file = WritePrivate("status.json", Old);
        FileInfo info = new(file);
        FileSecurity wider = info.GetAccessControl();
        wider.AddAccessRule(new FileSystemAccessRule(Users(), FileSystemRights.Read, AccessControlType.Allow));
        info.SetAccessControl(wider);

        Assert.Equal(PrivateEntry.Refused, PrivateFolder.Read(Data, "status.json", 1024, out byte[] bytes));
        Assert.Empty(bytes);
        Assert.False(PrivateFolder.Replace(Data, "status.json", "new"u8.ToArray()));
        Assert.Throws<IOException>(() => PrivateFileWriter.Write(file, "new"u8.ToArray()));
        Assert.False(PrivateFolder.Delete(Data, "status.json"));
        Assert.Equal(Old, File.ReadAllText(file));
        Assert.Contains(Rules(file), rule => rule.IdentityReference.Equals(Users()));
    }

    [WindowsFact]
    public void AFolderOpenToOthers_IsRefusedWithEverythingInIt()
    {
        string file = WritePrivate(SettingsStore.FileName, Old);
        DirectoryInfo info = new(Data);
        DirectorySecurity wider = info.GetAccessControl();
        wider.AddAccessRule(new FileSystemAccessRule(Users(), FileSystemRights.ListDirectory, AccessControlType.Allow));
        info.SetAccessControl(wider);

        Assert.False(PrivateFolder.MakeOrCheck(Data));
        Assert.Equal(PrivateEntry.Refused, PrivateFolder.Read(Data, SettingsStore.FileName, 1024, out _));
        Assert.False(PrivateFolder.Create(Data, "new.json", "new"u8.ToArray()));
        Assert.Null(FolderHandleWriter.OpenLockFile(Data, SettingsLock.FileName));
        Assert.Equal(SettingsFileKind.Unusable, new SettingsFile(Data, TimeProvider.System).Read().Kind);
        Assert.Equal([file], Directory.GetFileSystemEntries(Data));
    }

    /// <summary>Another account's entry: the check asks for the owner, here with another account injected.</summary>
    [WindowsFact]
    public void AnEntryOfAnotherAccount_IsNotPrivate()
    {
        Assert.True(PrivateFolder.MakeOrCheck(Data));
        using SafeFileHandle opened = WindowsFiles.OpenPrivateFolder(Data)!;

        Assert.True(WindowsFiles.IsPrivate(opened, WindowsFiles.CurrentUser()));
        Assert.False(WindowsFiles.IsPrivate(opened, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)));
    }

    // --- AC-4, AC-12: links ---------------------------------------------------------------------------

    [WindowsLinkTheory]
    [InlineData(SettingsStore.FileName)]
    [InlineData(StatusStore.FileName)]
    public void ALinkInPlaceOfADataFile_IsRefused_AndItsTargetStays(string name)
    {
        Assert.True(PrivateFolder.MakeOrCheck(Data));
        string elsewhere = Path.Combine(folder, "elsewhere");
        Assert.True(PrivateFolder.MakeOrCheck(elsewhere));
        Assert.True(PrivateFolder.Create(elsewhere, "target.json", Encoding.UTF8.GetBytes(Old)));
        string target = Path.Combine(elsewhere, "target.json");
        string link = Path.Combine(Data, name);
        File.CreateSymbolicLink(link, target);

        Assert.Equal(PrivateEntry.Refused, PrivateFolder.Read(Data, name, 1024, out _));
        Assert.Null(StoredFile.ReadBytes(link, 1024));
        Assert.Throws<IOException>(() => PrivateFileWriter.Write(link, "new"u8.ToArray()));
        if (name == SettingsStore.FileName)
        {
            Assert.Equal(SettingsFileKind.Linked, new SettingsFile(Data, TimeProvider.System).Read().Kind);
        }

        Assert.Equal(Old, File.ReadAllText(target));
        Assert.Equal(target, new FileInfo(link).LinkTarget);
    }

    [WindowsLinkTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALinkInPlaceOfTheDataFolder_IsRefused_AndItsTargetStays(bool junction)
    {
        string target = Path.Combine(folder, "elsewhere");
        Assert.True(PrivateFolder.MakeOrCheck(target));
        Assert.True(PrivateFolder.Create(target, SettingsStore.FileName, Encoding.UTF8.GetBytes(Old)));
        Link(Data, target, junction);

        Assert.False(PrivateFolder.MakeOrCheck(Data));
        Assert.Equal(PrivateEntry.Refused, PrivateFolder.Read(Data, SettingsStore.FileName, 1024, out _));
        Assert.Throws<IOException>(
            () => PrivateFileWriter.Write(Path.Combine(Data, StatusStore.FileName), "new"u8.ToArray()));
        Assert.Null(FolderHandleWriter.OpenLockFile(Data, SettingsLock.FileName));
        Assert.Equal([SettingsStore.FileName], Directory.GetFiles(target).Select(Path.GetFileName));
        Assert.Equal(Old, File.ReadAllText(Path.Combine(target, SettingsStore.FileName)));
    }

    /// <summary>The files of a factory root that the worker reads: <c>projects.json</c> and a job's <c>state.json</c>,
    /// with a link in place of the file or of each folder that leads to it.</summary>
    [WindowsLinkTheory]
    [InlineData("factory/projects.json", 0)]
    [InlineData("factory/projects.json", 1)]
    [InlineData("factory/jobs/1-a/state.json", 0)]
    [InlineData("factory/jobs/1-a/state.json", 1)]
    [InlineData("factory/jobs/1-a/state.json", 2)]
    [InlineData("factory/jobs/1-a/state.json", 3)]
    public void ALinkOnTheWayToAFileOfTheRoot_IsRefused_AndItsTargetStays(string file, int levelsAbove)
    {
        string root = Path.Combine(folder, "root");
        string path = Path.Combine([root, .. file.Split('/')]);
        string[] folders = file.Split('/')[..^1];
        string name = Path.GetFileName(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Old);
        Assert.Equal(Old, Encoding.UTF8.GetString(FolderHandleWriter.ReadNoFollow(root, folders, name, 1024)!));

        string moved = path;
        for (int level = 0; level < levelsAbove; level++)
        {
            moved = Path.GetDirectoryName(moved)!;
        }

        string target = Path.Combine(folder, "target");
        Directory.Move(moved, target);
        if (levelsAbove == 0)
        {
            File.CreateSymbolicLink(moved, target);
        }
        else
        {
            Link(moved, target, junction: true);
        }

        // The positive control: Windows itself follows the link.
        Assert.Equal(Old, File.ReadAllText(path));
        Assert.Null(FolderHandleWriter.ReadNoFollow(root, folders, name, 1024));
        Assert.Equal(Old, File.ReadAllText(path));
    }

    // --- AC-12: the lock ------------------------------------------------------------------------------

    [WindowsFact]
    public void ASecondProcess_CantTakeTheHeldLock()
    {
        Assert.True(PrivateFolder.MakeOrCheck(Data));
        string python = TestPrograms.Find("python") ?? throw new InvalidOperationException("python was not found.");
        string file = Path.Combine(Data, SettingsLock.FileName);

        using (SettingsLock? held = SettingsLock.Take(Data, TimeProvider.System))
        {
            Assert.NotNull(held);
            Assert.Equal("held", TryFromPython(python, file));
        }

        Assert.Equal("free", TryFromPython(python, file));
        AssertPrivate(Data);
    }

    // --- helpers -------------------------------------------------------------------------------------

    /// <summary>Asserts with .NET's own calls that the current user owns <paramref name="data"/> and everything in it and
    /// that no access list names anyone else.</summary>
    internal static void AssertPrivate(string data)
    {
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User!;
        foreach (string path in Directory.GetFileSystemEntries(data, "*", SearchOption.AllDirectories).Prepend(data))
        {
            FileSystemSecurity security = Security(path);
            Assert.True(user.Equals(security.GetOwner(typeof(SecurityIdentifier))), "another owner: " + path);
            AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            Assert.NotEmpty(rules);
            Assert.All(rules.Cast<FileSystemAccessRule>(),
                rule => Assert.True(user.Equals(rule.IdentityReference), "open to " + rule.IdentityReference + ": " + path));
        }
    }

    private static FileSystemSecurity Security(string path)
    {
        return Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();
    }

    private static IEnumerable<FileSystemAccessRule> Rules(string path)
    {
        return Security(path).GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
    }

    private static SecurityIdentifier Users()
    {
        return new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
    }

    private string WritePrivate(string name, string text)
    {
        Assert.True(PrivateFolder.MakeOrCheck(Data));
        Assert.True(PrivateFolder.Create(Data, name, Encoding.UTF8.GetBytes(text)));
        return Path.Combine(Data, name);
    }

    /// <summary>A symbolic link, or a junction, which .NET can't make.</summary>
    private static void Link(string link, string target, bool junction)
    {
        if (!junction)
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        Capture(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d", "/c", "mklink", "/J", link, target);
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
    }

    private static string TryFromPython(string python, string file)
    {
        const string Script = """
            import msvcrt, sys
            with open(sys.argv[1], "r+b", buffering=0) as f:
                try:
                    msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
                except OSError:
                    print("held")
                else:
                    msvcrt.locking(f.fileno(), msvcrt.LK_UNLCK, 1)
                    print("free")
            """;
        return Capture(python, "-c", Script, file).Trim();
    }

    private static string Capture(string program, params string[] arguments)
    {
        ProcessStartInfo start = new(program) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        string text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return text;
    }
}
