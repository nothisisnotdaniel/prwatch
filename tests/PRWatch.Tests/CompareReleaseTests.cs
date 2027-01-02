using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace PRWatch.Tests;

/// <summary>Runs <c>.github/scripts/compare-release.py</c> on pairs of tarballs built with
/// <see cref="TarWriter"/> in the test's own temp folder, with only <c>PATH=/usr/bin:/bin</c> in its environment.</summary>
public sealed class CompareReleaseTests : IDisposable
{
    private const string ScriptPath = ".github/scripts/compare-release.py";
    private const string Top = "prwatch-0.1.0-osx-arm64";
    private const string Endpoints = Top + "/PRWatch.staticwebassets.endpoints.json";
    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode ExecMode = FileMode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    /// <summary>Only ends a script that hangs: it takes about 0.1 s, but a loaded machine can hold up its start for
    /// seconds.</summary>
    private static readonly TimeSpan ProcessLimit = TimeSpan.FromSeconds(60);

    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-compare-").FullName;

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void IdenticalPair_Passes()
    {
        (int code, _, string error) = Compare(Base(), Base());

        Assert.Equal(0, code);
        Assert.Equal("", error);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void EndpointsDifferingOnlyInLastModified_Pass()
    {
        List<Member> other = Base();
        Replace(other, Endpoints, EndpointsJson("Fri, 21 Nov 2026 09:15:42 GMT", "Sat, 22 Nov 2026 23:59:59 GMT"));

        (int code, _, string error) = Compare(Base(), other);

        Assert.Equal(0, code);
        Assert.Equal("", error);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("missing", "member missing from downloaded: \"" + Top + "/wwwroot/index.html\"")]
    [InlineData("extra", "extra member in downloaded: \"" + Top + "/extra.txt\"")]
    [InlineData("bytes", "file bytes differ: \"" + Top + "/PRWatch\"")]
    [InlineData("exec", "mode differs: \"" + Top + "/PRWatch\"")]
    [InlineData("user-exec", "mode differs: \"" + Top + "/PRWatch\"")]
    [InlineData("setuid", "downloaded has a member with an unsafe mode 4755: \"" + Top + "/PRWatch\"")]
    [InlineData("setgid", "downloaded has a member with an unsafe mode 2755: \"" + Top + "/PRWatch\"")]
    [InlineData("group-write", "downloaded has a member with an unsafe mode 0775: \"" + Top + "/PRWatch\"")]
    [InlineData("other-write", "downloaded has a member with an unsafe mode 0757: \"" + Top + "/PRWatch\"")]
    [InlineData("group-exec", "mode differs: \"" + Top + "/PRWatch\"")]
    [InlineData("other-exec", "mode differs: \"" + Top + "/PRWatch\"")]
    [InlineData("dir-sticky", "downloaded has a member with an unsafe mode 1755: \"" + Top + "/wwwroot\"")]
    [InlineData("dir-other-write", "downloaded has a member with an unsafe mode 0757: \"" + Top + "/wwwroot\"")]
    [InlineData("type", "member type differs: \"" + Top + "/wwwroot/index.html\"")]
    [InlineData("symlink", "downloaded has a symlink: \"" + Top + "/link\"")]
    [InlineData("hardlink", "downloaded has a hard link or device: \"" + Top + "/hard\"")]
    [InlineData("device", "downloaded has a hard link or device: \"" + Top + "/dev\"")]
    [InlineData("fifo", "downloaded has a hard link or device: \"" + Top + "/fifo\"")]
    [InlineData("absolute", "downloaded has a member with an absolute name: \"/" + Top + "/x\"")]
    [InlineData("dotdot", "downloaded has a member with a .. component: \"" + Top + "/../x\"")]
    [InlineData("dot", "downloaded has a member with an empty or . component: \"" + Top + "/./x\"")]
    [InlineData("outside", "downloaded has a member outside the top folder: \"other/x\"")]
    [InlineData("duplicate", "downloaded has a duplicate member: \"" + Top + "/PRWatch\"")]
    [InlineData("endpoints", "endpoints file differs outside Last-Modified: \"" + Endpoints + "\"")]
    [InlineData("malformed", "downloaded has a malformed Last-Modified value in: \"" + Endpoints + "\"")]
    [InlineData("malformed-type", "downloaded has a malformed Last-Modified value in: \"" + Endpoints + "\"")]
    [InlineData("not-json", "downloaded has an endpoints file that is not valid JSON: \"" + Endpoints + "\"")]
    [InlineData("duplicate-key", "downloaded has an endpoints file that is not valid JSON: \"" + Endpoints + "\"")]
    [InlineData("built-symlink", "built has a symlink: \"" + Top + "/link\"")]
    [InlineData("built-malformed", "built has a malformed Last-Modified value in: \"" + Endpoints + "\"")]
    [InlineData("control-name", "extra member in downloaded: \"" + Top + "/a\\nb\"")]
    public void AnyDifferenceOrUnsafeMember_FailsWithOneLineNamingTheMember(string scene, string line)
    {
        List<Member> built = Base();
        List<Member> downloaded = Base();
        switch (scene)
        {
            case "missing":
                downloaded.RemoveAll(member => member.Name == Top + "/wwwroot/index.html");
                break;
            case "extra":
                downloaded.Add(File(Top + "/extra.txt", "x"));
                break;
            case "bytes":
                Replace(downloaded, Top + "/PRWatch", "app!\n");
                break;
            case "exec":
                SetMode(downloaded, Top + "/PRWatch", FileMode);
                break;
            case "user-exec":
                SetMode(downloaded, Top + "/PRWatch", ExecMode & ~UnixFileMode.UserExecute);
                break;
            case "setuid":
                SetMode(downloaded, Top + "/PRWatch", ExecMode | UnixFileMode.SetUser);
                break;
            case "setgid":
                SetMode(downloaded, Top + "/PRWatch", ExecMode | UnixFileMode.SetGroup);
                break;
            case "group-write":
                SetMode(downloaded, Top + "/PRWatch", ExecMode | UnixFileMode.GroupWrite);
                break;
            case "other-write":
                SetMode(downloaded, Top + "/PRWatch", ExecMode | UnixFileMode.OtherWrite);
                break;
            case "group-exec":
                SetMode(downloaded, Top + "/PRWatch", ExecMode & ~UnixFileMode.GroupExecute);
                break;
            case "other-exec":
                SetMode(downloaded, Top + "/PRWatch", ExecMode & ~UnixFileMode.OtherExecute);
                break;
            case "dir-sticky":
                SetMode(downloaded, Top + "/wwwroot", ExecMode | UnixFileMode.StickyBit);
                break;
            case "dir-other-write":
                SetMode(downloaded, Top + "/wwwroot", ExecMode | UnixFileMode.OtherWrite);
                break;
            case "type":
                downloaded.RemoveAll(member => member.Name == Top + "/wwwroot/index.html");
                downloaded.Add(Folder(Top + "/wwwroot/index.html"));
                break;
            case "symlink":
                downloaded.Add(new Member(Top + "/link", TarEntryType.SymbolicLink, FileMode, "", "PRWatch"));
                break;
            case "built-symlink":
                built.Add(new Member(Top + "/link", TarEntryType.SymbolicLink, FileMode, "", "PRWatch"));
                break;
            case "hardlink":
                downloaded.Add(new Member(Top + "/hard", TarEntryType.HardLink, FileMode, "", Top + "/PRWatch"));
                break;
            case "device":
                downloaded.Add(new Member(Top + "/dev", TarEntryType.CharacterDevice, FileMode, "", ""));
                break;
            case "fifo":
                downloaded.Add(new Member(Top + "/fifo", TarEntryType.Fifo, FileMode, "", ""));
                break;
            case "absolute":
                downloaded.Add(File("/" + Top + "/x", "x"));
                break;
            case "dotdot":
                downloaded.Add(File(Top + "/../x", "x"));
                break;
            case "dot":
                downloaded.Add(File(Top + "/./x", "x"));
                break;
            case "outside":
                downloaded.Add(File("other/x", "x"));
                break;
            case "duplicate":
                downloaded.Add(File(Top + "/PRWatch", "app\n", ExecMode));
                break;
            case "endpoints":
                Replace(downloaded, Endpoints, EndpointsJson("Thu, 20 Nov 2026 10:00:00 GMT", "Thu, 20 Nov 2026 10:00:01 GMT").Replace("\"ETag\"", "\"Etag\"", StringComparison.Ordinal));
                break;
            case "malformed":
                Replace(downloaded, Endpoints, EndpointsJson("Thu, 20 Nov 2026 10:00:00 GMT", "yesterday"));
                break;
            case "malformed-type":
                Replace(downloaded, Endpoints, EndpointsJson("Thu, 20 Nov 2026 10:00:00 GMT", "Thu, 20 Nov 2026 10:00:00 GMT").Replace("\"Value\": \"Thu, 20 Nov 2026 10:00:00 GMT\" }", "\"Value\": 1 }", StringComparison.Ordinal));
                break;
            case "built-malformed":
                Replace(built, Endpoints, EndpointsJson("Thu, 20 Nov 2026 10:00:00 GMT", "Thu, 20 Nov 2026 10:00:00 GMT\n"));
                break;
            case "not-json":
                Replace(downloaded, Endpoints, "{");
                break;
            case "duplicate-key":
                Replace(downloaded, Endpoints, "{ \"Version\": 1, \"Version\": 1 }");
                break;
            case "control-name":
                downloaded.Add(File(Top + "/a\nb", "x"));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scene));
        }

        (int code, string output, string error) = Compare(built, downloaded);

        Assert.Equal(1, code);
        Assert.Equal("", output);
        Assert.Equal(line + "\n", error);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [MemberData(nameof(UnsafeBitCases))]
    public void UnsafeBitOnOneSide_FailsNamingThatSideAndTheMode(string side, UnixFileMode bit, string member)
    {
        List<Member> built = Base();
        List<Member> downloaded = Base();
        SetMode(side == "built" ? built : downloaded, member, ExecMode | bit);

        (int code, string output, string error) = Compare(built, downloaded);

        string mode = Convert.ToString((int)(ExecMode | bit), 8).PadLeft(4, '0');
        Assert.Equal(1, code);
        Assert.Equal("", output);
        Assert.Equal(side + " has a member with an unsafe mode " + mode + ": \"" + member + "\"\n", error);
    }

    public static TheoryData<string, UnixFileMode, string> UnsafeBitCases()
    {
        TheoryData<string, UnixFileMode, string> cases = [];
        foreach (string side in new[] { "built", "downloaded" })
        {
            foreach (UnixFileMode bit in new[]
            {
                UnixFileMode.SetUser, UnixFileMode.SetGroup, UnixFileMode.StickyBit, UnixFileMode.GroupWrite,
                UnixFileMode.OtherWrite,
            })
            {
                foreach (string member in new[] { Top + "/PRWatch", Top + "/wwwroot" })
                {
                    cases.Add(side, bit, member);
                }
            }
        }

        return cases;
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void SameUnsafeModeOnBothSides_FailsNamingBuilt()
    {
        List<Member> built = Base();
        List<Member> downloaded = Base();
        foreach (List<Member> members in new[] { built, downloaded })
        {
            SetMode(members, Top + "/PRWatch", ExecMode | UnixFileMode.GroupWrite);
        }

        (int code, string output, string error) = Compare(built, downloaded);

        Assert.Equal(1, code);
        Assert.Equal("", output);
        Assert.Equal("built has a member with an unsafe mode 0775: \"" + Top + "/PRWatch\"\n", error);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void ShippedModes_Pass()
    {
        UnixFileMode userOnlyExec = FileMode | UnixFileMode.UserExecute;
        List<Member> built = Base();
        List<Member> downloaded = Base();
        foreach (List<Member> members in new[] { built, downloaded })
        {
            members.Add(File(Top + "/createdump", "dump\n", userOnlyExec));
        }

        (int code, string output, string error) = Compare(built, downloaded);

        Assert.Equal("755", Convert.ToString((int)ExecMode, 8));
        Assert.Equal("744", Convert.ToString((int)userOnlyExec, 8));
        Assert.Equal("644", Convert.ToString((int)FileMode, 8));
        Assert.Equal(0, code);
        Assert.Equal("", output);
        Assert.Equal("", error);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void FileTypeBitsAboveThePermissionBits_AreIgnored()
    {
        string plain = WriteUstarArchive("built.tar.gz", Top + "/PRWatch", null);
        string typed = WriteUstarArchive("downloaded.tar.gz", Top + "/PRWatch", "0100755");
        string typedSetuid = WriteUstarArchive("setuid.tar.gz", Top + "/PRWatch", "0104755");

        (int code, string output, string error) = Run([plain, typed]);
        (int setuidCode, _, string setuidError) = Run([plain, typedSetuid]);

        Assert.NotEqual(System.IO.File.ReadAllBytes(plain), System.IO.File.ReadAllBytes(typed));
        Assert.Equal(0, code);
        Assert.Equal("", output);
        Assert.Equal("", error);
        Assert.Equal(1, setuidCode);
        Assert.Equal("downloaded has a member with an unsafe mode 4755: \"" + Top + "/PRWatch\"\n", setuidError);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("garbage")]
    [InlineData("plain-tar")]
    [InlineData("truncated")]
    [InlineData("absent")]
    public void UnreadableArchive_Fails(string scene)
    {
        string built = WriteArchive("built.tar.gz", Base());
        string downloaded = Path.Combine(folder, "downloaded.tar.gz");
        byte[] good = System.IO.File.ReadAllBytes(built);
        switch (scene)
        {
            case "garbage":
                System.IO.File.WriteAllText(downloaded, "not an archive");
                break;
            case "plain-tar":
                using (FileStream stream = System.IO.File.Create(downloaded))
                {
                    TarFile.CreateFromDirectory(Directory.CreateDirectory(Path.Combine(folder, "plain")).FullName, stream, includeBaseDirectory: false);
                }

                break;
            case "truncated":
                System.IO.File.WriteAllBytes(downloaded, good[..(good.Length / 2)]);
                break;
            default:
                break;
        }

        (int code, _, string error) = Run([built, downloaded]);

        Assert.Equal(1, code);
        Assert.Single(error.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("cannot read", error, StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void WrongArgumentCount_Fails(int count)
    {
        string archive = WriteArchive("one.tar.gz", Base());

        (int code, _, string error) = Run([.. Enumerable.Repeat(archive, count)]);

        Assert.Equal(2, code);
        Assert.Equal("usage: compare-release.py [--signed] <built.tar.gz> <downloaded.tar.gz>\n", error);

        (int signedCode, _, string signedError) = Run(["--signed", .. Enumerable.Repeat(archive, count)]);

        Assert.Equal(2, signedCode);
        Assert.Equal(error, signedError);
    }

    // --- job 1103, AC-6: --signed ------------------------------------------------------------------

    /// <summary>Another signature of another size, with every size that follows from it.</summary>
    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("PRWatch")]
    [InlineData("PRWatch.Worker")]
    [InlineData("createdump")]
    [InlineData("libcoreclr.dylib")]
    public void Signed_AFileThatDiffersOnlyInItsSignature_PassesOnlyWithTheOption(string name)
    {
        List<Member> built = WithFile(name, MachO(signatureSize: 48, signatureByte: 1));
        List<Member> downloaded = WithFile(name, MachO(signatureSize: 4096, signatureByte: 2));

        (int code, string output, string error) = Compare(built, downloaded, signed: true);
        (int plainCode, _, string plainError) = Compare(built, downloaded);

        Assert.Equal("", error);
        Assert.Equal("", output);
        Assert.Equal(0, code);
        Assert.Equal(1, plainCode);
        Assert.Equal("file bytes differ: \"" + Top + "/" + name + "\"\n", plainError);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("PRWatch.dll")]
    [InlineData("wwwroot/PRWatch")]
    [InlineData("wwwroot/lib.dylib")]
    [InlineData("libcoreclr.dylib.txt")]
    public void Signed_AnyOtherFile_MustHaveTheSameBytes(string name)
    {
        List<Member> built = WithFile(name, MachO(signatureSize: 48, signatureByte: 1));
        List<Member> downloaded = WithFile(name, MachO(signatureSize: 48, signatureByte: 2));

        (int code, _, string error) = Compare(built, downloaded, signed: true);

        Assert.Equal(1, code);
        Assert.Equal("file bytes differ: \"" + Top + "/" + name + "\"\n", error);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("header byte", "file bytes differ outside the signature")]
    [InlineData("code byte", "file bytes differ outside the signature")]
    [InlineData("symbol byte", "file bytes differ outside the signature")]
    [InlineData("segment protection", "file bytes differ outside the signature")]
    [InlineData("longer code", "signature offset differs")]
    [InlineData("data after the signature", "downloaded has a Mach-O file with a signature that does not end at the end of the file")]
    [InlineData("signature past the end", "downloaded has a Mach-O file with a signature that does not end at the end of the file")]
    [InlineData("short linkedit", "downloaded has a Mach-O file with a __LINKEDIT segment that does not end at the end of the file")]
    [InlineData("signature before linkedit", "downloaded has a Mach-O file with a signature outside __LINKEDIT")]
    [InlineData("signature over the commands", "downloaded has a Mach-O file with a signature outside __LINKEDIT")]
    [InlineData("vm size below", "downloaded has a Mach-O file with a wrong vm size of __LINKEDIT")]
    [InlineData("vm size above", "downloaded has a Mach-O file with a wrong vm size of __LINKEDIT")]
    [InlineData("no signature", "downloaded has a Mach-O file with no LC_CODE_SIGNATURE command")]
    [InlineData("two signatures", "downloaded has a Mach-O file with two LC_CODE_SIGNATURE commands")]
    [InlineData("no linkedit", "downloaded has a Mach-O file with no __LINKEDIT segment")]
    [InlineData("two linkedits", "downloaded has a Mach-O file with two __LINKEDIT segments")]
    [InlineData("commands past the end", "downloaded has a Mach-O file with malformed load commands")]
    [InlineData("empty command", "downloaded has a Mach-O file with malformed load commands")]
    [InlineData("command past the others", "downloaded has a Mach-O file with malformed load commands")]
    [InlineData("too many commands", "downloaded has a Mach-O file with malformed load commands")]
    [InlineData("too few commands", "downloaded has a Mach-O file with malformed load commands")]
    [InlineData("universal", "downloaded has a file that is not a 64-bit thin Mach-O")]
    [InlineData("32-bit", "downloaded has a file that is not a 64-bit thin Mach-O")]
    [InlineData("big-endian", "downloaded has a file that is not a 64-bit thin Mach-O")]
    [InlineData("cut header", "downloaded has a file that is not a 64-bit thin Mach-O")]
    [InlineData("empty", "downloaded has a file that is not a 64-bit thin Mach-O")]
    public void Signed_AnyOtherDifferenceOrFault_FailsWithOneLineNamingTheMember(string fault, string line)
    {
        List<Member> built = WithFile("PRWatch.Worker", MachO());
        List<Member> downloaded = WithFile("PRWatch.Worker", Faulty(fault));

        (int code, string output, string error) = Compare(built, downloaded, signed: true);

        Assert.Equal(1, code);
        Assert.Equal("", output);
        Assert.Equal(line + ": \"" + Top + "/PRWatch.Worker\"\n", error);
    }

    /// <summary>A fault that both sides share is a fault too.</summary>
    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Signed_TheSameFaultOnBothSides_FailsNamingBuilt()
    {
        List<Member> members = WithFile("PRWatch.Worker", Faulty("vm size above"));

        (int code, _, string error) = Compare(members, members, signed: true);

        Assert.Equal(1, code);
        Assert.StartsWith("built has a Mach-O file with a wrong vm size", error, StringComparison.Ordinal);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Signed_TheLargestVmSize_Passes()
    {
        byte[] file = MachO();
        Put64(file, LinkeditVmSize, (ulong)(file.Length - LinkeditStart) + 16383);

        (int code, _, string error) = Compare(
            WithFile("PRWatch.Worker", MachO()), WithFile("PRWatch.Worker", file), signed: true);

        Assert.Equal("", error);
        Assert.Equal(0, code);
    }

    /// <summary>A library of the running .NET runtime, signed again ad hoc in the test's folder.</summary>
    [MacFact(SkipReasons.MacScripts)]
    public void Signed_ARealLibrarySignedAgain_Passes()
    {
        byte[] original = System.IO.File.ReadAllBytes(
            Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "libSystem.Native.dylib"));
        string copy = Path.Combine(folder, "lib.dylib");
        System.IO.File.WriteAllBytes(copy, original);
        using (Process process = Process.Start("/usr/bin/codesign",
            ["--force", "--options", "runtime", "--timestamp=none", "--sign", "-", "--identifier", new string('x', 90), copy]))
        {
            Assert.True(process.WaitForExit(ProcessLimit));
            Assert.Equal(0, process.ExitCode);
        }

        byte[] again = System.IO.File.ReadAllBytes(copy);
        List<Member> built = WithFile("libSystem.Native.dylib", original);
        List<Member> downloaded = WithFile("libSystem.Native.dylib", again);

        (int code, _, string error) = Compare(built, downloaded, signed: true);
        (int plainCode, _, _) = Compare(built, downloaded);

        Assert.Equal("", error);
        Assert.Equal(0, code);
        Assert.Equal(1, plainCode);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Run_ExtractsNothing()
    {
        List<Member> downloaded = Base();
        downloaded.Add(File(Top + "/extra.txt", "x"));
        string built = WriteArchive("built.tar.gz", Base());
        string other = WriteArchive("downloaded.tar.gz", downloaded);
        string work = Directory.CreateDirectory(Path.Combine(folder, "work")).FullName;

        (int same, _, _) = Run([built, built], work);
        (int differs, _, _) = Run([built, other], work);
        (int signedDiffers, _, _) = Run(["--signed", built, other], work);

        Assert.Equal(0, same);
        Assert.Equal(1, differs);
        Assert.Equal(1, signedDiffers);
        Assert.Empty(Directory.EnumerateFileSystemEntries(work));
        Assert.Equal(
            ["built.tar.gz", "downloaded.tar.gz", "work"],
            Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    private sealed record Member(string Name, TarEntryType Type, UnixFileMode Mode, string Content, string Link)
    {
        /// <summary>The content of a binary file; null means <see cref="Content"/> as UTF-8.</summary>
        public byte[]? Bytes { get; init; }

        public MemoryStream Open()
        {
            return new MemoryStream(Bytes ?? Encoding.UTF8.GetBytes(Content));
        }
    }

    // Where MachO() puts its parts: the header, three load commands, code, and __LINKEDIT with symbols and signature.
    private const int TextCommand = 32;
    private const int LinkeditCommand = TextCommand + 72;
    private const int LinkeditVmSize = LinkeditCommand + 32;
    private const int LinkeditFileStart = LinkeditCommand + 40;
    private const int LinkeditFileSize = LinkeditCommand + 48;
    private const int SignatureCommand = LinkeditCommand + 72;
    private const int CodeStart = SignatureCommand + 16;
    private const int LinkeditStart = 256;
    private const int SymbolsLength = 64;

    /// <summary>A small 64-bit thin Mach-O file: <c>__TEXT</c>, <c>__LINKEDIT</c> and <c>LC_CODE_SIGNATURE</c>, the
    /// signature at the end.</summary>
    private static byte[] MachO(int signatureSize = 48, byte signatureByte = 1, int symbols = SymbolsLength)
    {
        int signatureStart = LinkeditStart + symbols;
        byte[] file = new byte[signatureStart + signatureSize];
        Put32(file, 0, 0xFEEDFACF);
        Put32(file, 4, 0x0100000C);
        Put32(file, 12, 2);
        Put32(file, 16, 3);
        Put32(file, 20, CodeStart - TextCommand);
        PutSegment(file, TextCommand, "__TEXT", 0, LinkeditStart);
        PutSegment(file, LinkeditCommand, "__LINKEDIT", LinkeditStart, symbols + signatureSize);
        Put32(file, SignatureCommand, 0x1D);
        Put32(file, SignatureCommand + 4, 16);
        Put32(file, SignatureCommand + 8, (uint)signatureStart);
        Put32(file, SignatureCommand + 12, (uint)signatureSize);
        file.AsSpan(CodeStart, signatureStart - CodeStart).Fill(0xC0);
        file.AsSpan(signatureStart).Fill(signatureByte);
        return file;
    }

    private static void PutSegment(byte[] file, int at, string name, int start, int size)
    {
        Put32(file, at, 0x19);
        Put32(file, at + 4, 72);
        Encoding.ASCII.GetBytes(name).CopyTo(file, at + 8);
        Put64(file, at + 32, (ulong)((size + 16383) / 16384 * 16384));
        Put64(file, at + 40, (ulong)start);
        Put64(file, at + 48, (ulong)size);
    }

    private static void Put32(byte[] file, int at, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at), value);
    }

    private static void Put64(byte[] file, int at, ulong value)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(at), value);
    }

    private static byte[] Faulty(string fault)
    {
        byte[] file = MachO();
        int signatureStart = LinkeditStart + SymbolsLength;
        switch (fault)
        {
            case "header byte":
                file[24] ^= 1;
                break;
            case "code byte":
                file[CodeStart] ^= 1;
                break;
            case "symbol byte":
                file[signatureStart - 1] ^= 1;
                break;
            case "segment protection":
                file[LinkeditCommand + 56] ^= 1;
                break;
            case "longer code":
                return MachO(symbols: SymbolsLength + 16);
            case "data after the signature":
                file = [.. file, 0];
                Put64(file, LinkeditFileSize, (ulong)(file.Length - LinkeditStart));
                break;
            case "signature past the end":
                Put32(file, SignatureCommand + 12, 49);
                break;
            case "short linkedit":
                Put64(file, LinkeditFileSize, (ulong)(file.Length - LinkeditStart - 1));
                break;
            case "signature before linkedit":
                Put64(file, LinkeditFileStart, (ulong)signatureStart + 8);
                Put64(file, LinkeditFileSize, (ulong)(file.Length - signatureStart - 8));
                break;
            case "signature over the commands":
                Put32(file, SignatureCommand + 8, 40);
                Put32(file, SignatureCommand + 12, (uint)file.Length - 40);
                break;
            case "vm size below":
                Put64(file, LinkeditVmSize, (ulong)(file.Length - LinkeditStart - 1));
                break;
            case "vm size above":
                Put64(file, LinkeditVmSize, (ulong)(file.Length - LinkeditStart) + 16384);
                break;
            case "no signature":
                Put32(file, SignatureCommand, 0x1B);
                break;
            case "two signatures":
                // __TEXT makes room for a second LC_CODE_SIGNATURE and one other command.
                Put32(file, TextCommand, 0x1D);
                Put32(file, TextCommand + 4, 16);
                Put32(file, TextCommand + 16, 0x1B);
                Put32(file, TextCommand + 20, 56);
                Put32(file, 16, 4);
                break;
            case "no linkedit":
                Encoding.ASCII.GetBytes("__LINKEDIX").CopyTo(file, LinkeditCommand + 8);
                break;
            case "two linkedits":
                Encoding.ASCII.GetBytes("__LINKEDIT").CopyTo(file, TextCommand + 8);
                break;
            case "commands past the end":
                Put32(file, 20, (uint)file.Length);
                break;
            case "empty command":
                Put32(file, LinkeditCommand + 4, 0);
                break;
            case "command past the others":
                Put32(file, SignatureCommand + 4, 24);
                break;
            case "too many commands":
                Put32(file, 16, 4);
                break;
            case "too few commands":
                Put32(file, 16, 2);
                break;
            case "universal":
                BinaryPrimitives.WriteUInt32BigEndian(file, 0xCAFEBABE);
                break;
            case "32-bit":
                Put32(file, 0, 0xFEEDFACE);
                break;
            case "big-endian":
                BinaryPrimitives.WriteUInt32BigEndian(file, 0xFEEDFACF);
                break;
            case "cut header":
                return file[..31];
            case "empty":
                return [];
            default:
                throw new ArgumentOutOfRangeException(nameof(fault));
        }

        return file;
    }

    /// <summary><see cref="Base"/> with one more file, or with <c>PRWatch</c> replaced; <c>PRWatch</c> is always a
    /// Mach-O file.</summary>
    private static List<Member> WithFile(string name, byte[] bytes)
    {
        List<Member> members = Base();
        members.RemoveAll(member => member.Name == Top + "/PRWatch");
        if (name != "PRWatch")
        {
            members.Add(File(Top + "/PRWatch", "", ExecMode) with { Bytes = MachO() });
        }

        members.Add(File(Top + "/" + name, "", ExecMode) with { Bytes = bytes });
        return members;
    }

    private static Member File(string name, string content, UnixFileMode mode = FileMode)
    {
        return new Member(name, TarEntryType.RegularFile, mode, content, "");
    }

    private static Member Folder(string name)
    {
        return new Member(name, TarEntryType.Directory, ExecMode, "", "");
    }

    private static List<Member> Base()
    {
        return
        [
            Folder(Top),
            File(Top + "/PRWatch", "app\n", ExecMode),
            Folder(Top + "/wwwroot"),
            File(Top + "/wwwroot/index.html", "<!doctype html>\n"),
            File(Endpoints, EndpointsJson("Thu, 20 Nov 2026 10:00:00 GMT", "Thu, 20 Nov 2026 10:00:01 GMT")),
        ];
    }

    private static string EndpointsJson(string first, string second)
    {
        return "{\n  \"Version\": 1,\n  \"ManifestType\": \"Build\",\n  \"Endpoints\": [\n" +
            "    { \"Route\": \"index.html\", \"ResponseHeaders\": [ { \"Name\": \"ETag\", \"Value\": \"\\\"abc\\\"\" }, " +
            "{ \"Name\": \"Last-Modified\", \"Value\": \"" + first.Replace("\n", "\\n", StringComparison.Ordinal) + "\" } ] },\n" +
            "    { \"Route\": \"app.js\", \"ResponseHeaders\": [ { \"Name\": \"Last-Modified\", \"Value\": \"" +
            second.Replace("\n", "\\n", StringComparison.Ordinal) + "\" } ] }\n  ]\n}\n";
    }

    private static void Replace(List<Member> members, string name, string content)
    {
        int at = members.FindIndex(member => member.Name == name);
        members[at] = members[at] with { Content = content };
    }

    private static void SetMode(List<Member> members, string name, UnixFileMode mode)
    {
        int at = members.FindIndex(member => member.Name == name);
        members[at] = members[at] with { Mode = mode };
    }

    /// <summary>Writes <see cref="Base"/> as a ustar archive and, when <paramref name="rawMode"/> is given, puts
    /// those seven octal digits into the mode field of the header of <paramref name="member"/> (with a new header
    /// checksum), which <see cref="TarWriter"/> cannot do itself for bits above 0o7777.</summary>
    private string WriteUstarArchive(string name, string member, string? rawMode)
    {
        byte[] tar;
        using (MemoryStream buffer = new())
        {
            using (TarWriter writer = new(buffer, TarEntryFormat.Ustar, leaveOpen: true))
            {
                foreach (Member item in Base())
                {
                    UstarTarEntry entry = new(item.Type, item.Name) { Mode = item.Mode };
                    if (item.Type == TarEntryType.RegularFile)
                    {
                        entry.DataStream = item.Open();
                    }

                    writer.WriteEntry(entry);
                }
            }

            tar = buffer.ToArray();
        }

        if (rawMode is not null)
        {
            int header = FindHeader(tar, member);
            Encoding.ASCII.GetBytes(rawMode + "\0").CopyTo(tar, header + 100);
            Encoding.ASCII.GetBytes("        ").CopyTo(tar, header + 148);
            int sum = 0;
            for (int i = 0; i < 512; i++)
            {
                sum += tar[header + i];
            }

            Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, header + 148);
        }

        string path = Path.Combine(folder, name);
        using FileStream file = System.IO.File.Create(path);
        using GZipStream zip = new(file, CompressionLevel.Optimal);
        zip.Write(tar);
        return path;
    }

    private static int FindHeader(byte[] tar, string member)
    {
        int at = 0;
        while (at + 512 <= tar.Length && tar[at] != 0)
        {
            string entryName = Encoding.ASCII.GetString(tar, at, 100).TrimEnd('\0');
            if (entryName == member)
            {
                return at;
            }

            long size = Convert.ToInt64(Encoding.ASCII.GetString(tar, at + 124, 12).Trim('\0', ' '), 8);
            at += 512 + (int)((size + 511) / 512 * 512);
        }

        throw new InvalidOperationException("no header for " + member);
    }

    private string WriteArchive(string name, List<Member> members)
    {
        string path = Path.Combine(folder, name);
        using FileStream file = System.IO.File.Create(path);
        using GZipStream zip = new(file, CompressionLevel.Optimal);
        using TarWriter writer = new(zip, TarEntryFormat.Pax, leaveOpen: false);
        foreach (Member member in members)
        {
            PaxTarEntry entry = new(member.Type, member.Name) { Mode = member.Mode };
            if (member.Type is TarEntryType.SymbolicLink or TarEntryType.HardLink)
            {
                entry.LinkName = member.Link;
            }

            if (member.Type == TarEntryType.RegularFile)
            {
                entry.DataStream = member.Open();
            }

            writer.WriteEntry(entry);
        }

        return path;
    }

    private (int Code, string Stdout, string Stderr) Compare(List<Member> built, List<Member> downloaded, bool signed = false)
    {
        string[] option = signed ? ["--signed"] : [];
        return Run([.. option, WriteArchive("built.tar.gz", built), WriteArchive("downloaded.tar.gz", downloaded)]);
    }

    private (int Code, string Stdout, string Stderr) Run(string[] args, string? cwd = null)
    {
        string python = PollRunner.FindPython() ?? throw new InvalidOperationException("no python3");
        ProcessStartInfo start = new(python)
        {
            WorkingDirectory = cwd ?? folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add(RepoFiles.PathOf(ScriptPath));
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";

        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();
        if (!process.WaitForExit(ProcessLimit))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("compare-release.py did not exit within " + ProcessLimit.TotalSeconds + " s");
        }

        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
