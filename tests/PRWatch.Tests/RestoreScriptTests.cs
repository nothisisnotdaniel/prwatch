using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace PRWatch.Tests;

/// <summary>Runs <c>scripts/restore.sh</c> (a copy in its own temp repo folder) with <c>/bin/sh</c>, a temp
/// <c>HOME</c> and fake <c>security</c> and <c>dotnet</c> first on its <c>PATH</c>: the GitHub Packages token reaches
/// only the one <c>dotnet restore</c>, from the keychain or a private 0600 file, and is never printed. macOS only (the
/// script reads the keychain and uses BSD <c>stat</c>). After a successful restore the script checks the restored
/// RoomKit package against <c>roomkit.sha256</c>; the fake <c>dotnet</c> "restores" the bytes of
/// <c>package-bytes</c> (when present) into the NuGet packages folder.</summary>
public sealed class RestoreScriptTests : IDisposable
{
    private const string User = "octo-user";
    private const string Token = "ghp_Secret123";
    private const string Version = "0.1.0";
    private const string MismatchLine = "RoomKit.0.1.0.nupkg does not match roomkit.sha256; removed it from the NuGet packages folder.";
    private const string MissingLine = "RoomKit.0.1.0.nupkg is not in the restored packages.";
    private const string NoPinLine = "No pinned RoomKit version in src/PRWatch/PRWatch.csproj.";
    private static readonly byte[] PackageBytes = "roomkit package bytes"u8.ToArray();
    private static readonly TimeSpan ProcessLimit = TimeSpan.FromSeconds(10);

    private const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-restore-").FullName;
    private readonly string repo;
    private readonly string home;
    private readonly string bin;
    private readonly string dotnetLog;
    private readonly string securityLog;
    private readonly string keychain;
    private readonly string tokenFile;
    private readonly string packageBytes;

    public RestoreScriptTests()
    {
        repo = Path.Combine(folder, "repo");
        home = Path.Combine(folder, "home");
        bin = Path.Combine(folder, "fakebin");
        dotnetLog = Path.Combine(folder, "dotnet-calls");
        securityLog = Path.Combine(folder, "security-calls");
        keychain = Path.Combine(folder, "keychain");
        tokenFile = Path.Combine(home, "Library", "Application Support", "PRWatch", "github-packages");
        packageBytes = Path.Combine(folder, "package-bytes");
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        Directory.CreateDirectory(Path.GetDirectoryName(tokenFile)!);
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(keychain);
        File.Copy(RepoFiles.PathOf("scripts/restore.sh"), Path.Combine(repo, "scripts", "restore.sh"));
        File.WriteAllText(Path.Combine(repo, "restore-marker"), "");
        File.WriteAllText(Path.Combine(folder, "dotnet-exit"), "0\n");
        Directory.CreateDirectory(Path.Combine(repo, "src", "PRWatch"));
        WriteCsproj("    <PackageReference Include=\"RoomKit\" Version=\"[" + Version + "]\" />\n");
        File.WriteAllText(Path.Combine(repo, "roomkit.sha256"), HashOf(PackageBytes) + "  RoomKit." + Version + ".nupkg\n");
        File.WriteAllBytes(packageBytes, PackageBytes);
        WriteFake(
            "dotnet",
            "{ printf 'argv:'; printf ' %s' \"$@\"; printf '\\n'; if [ -f restore-marker ]; then echo 'cwd: repo root'; else echo 'cwd: elsewhere'; fi;" +
            " printf 'cred: %s\\n' \"${NuGetPackageSourceCredentials_github:-<unset>}\"; } >> '" + dotnetLog + "'\n" +
            "code=$(cat '" + Path.Combine(folder, "dotnet-exit") + "')\n" +
            "if [ \"$code\" = 0 ] && [ -f '" + packageBytes + "' ]; then\n" +
            "  dir=\"${NUGET_PACKAGES:-$HOME/.nuget/packages}/roomkit/" + Version + "\"\n" +
            "  mkdir -p \"$dir\" && cp '" + packageBytes + "' \"$dir/roomkit." + Version + ".nupkg\"\n" +
            "fi\n" +
            "exit \"$code\"\n");
        WriteFake(
            "security",
            "printf '%s\\n' \"$*\" >> '" + securityLog + "'\n" +
            "[ \"$1 $2 $3\" = \"find-generic-password -s prwatch-github-packages\" ] || exit 2\n" +
            "[ -f '" + keychain + "/user' ] || exit 44\n" +
            "if [ \"${4:-}\" = \"-w\" ]; then [ -f '" + keychain + "/deny' ] && exit 51; [ -f '" + keychain + "/locked' ] && exit 36; cat '" + keychain + "/token'; exit 0; fi\n" +
            "printf 'keychain: \"/Users/x/Library/Keychains/login.keychain-db\"\\nclass: \"genp\"\\nattributes:\\n'\n" +
            "printf '    \"acct\"<blob>=\"%s\"\\n' \"$(cat '" + keychain + "/user')\"\n" +
            "printf '    \"svce\"<blob>=\"prwatch-github-packages\"\\n'\n");
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void Script_IsExecutable_AndNotARoomKitCopy()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(Executable, File.GetUnixFileMode(RepoFiles.PathOf("scripts/restore.sh")));
        Assert.DoesNotContain("roomkit:app-begin", RepoFiles.Read("scripts/restore.sh"), StringComparison.Ordinal);
    }

    [Fact]
    public void Keychain_SetsTheCredentialOnlyForOneDotnetRestore_InTheRepoRoot_AndPassesItsExitCode()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(User, Token);
        File.WriteAllText(Path.Combine(folder, "dotnet-exit"), "3\n");

        (int code, string stdout, string stderr) = RunScript(["-r", "osx-arm64"]);

        Assert.Equal(3, code);
        Assert.Equal(
            [
                "argv: restore -r osx-arm64",
                "cwd: repo root",
                "cred: Username=" + User + ";Password=" + Token,
            ],
            File.ReadAllLines(dotnetLog));
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void File_IsUsed_WhenTheKeychainHasNoItem()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteTokenFile(User + ":" + Token + "\n", UnixFileMode.UserRead | UnixFileMode.UserWrite);

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.True(code == 0, stderr);
        Assert.Contains("cred: Username=" + User + ";Password=" + Token, File.ReadAllLines(dotnetLog));
        Assert.Contains("argv: restore", File.ReadAllLines(dotnetLog));
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void File_WithoutFinalNewline_IsUsed()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteTokenFile(User + ":" + Token, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.True(code == 0, stderr);
        Assert.Single(File.ReadAllLines(dotnetLog), line => line.StartsWith("argv: ", StringComparison.Ordinal));
        Assert.Contains("cred: Username=" + User + ";Password=" + Token, File.ReadAllLines(dotnetLog));
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void NoTokenAnywhere_FailsWithoutRunningDotnet()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        (int code, _, string stderr) = RunScript([]);

        Assert.Equal(1, code);
        Assert.Contains("No GitHub Packages token", stderr, StringComparison.Ordinal);
        Assert.Contains("security add-generic-password -s prwatch-github-packages -a <user> -T '' -w", stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(dotnetLog));
    }

    [Fact]
    public void DeniedKeychainPrompt_FailsWithoutRunningDotnet_AndDoesNotFallBackToTheFile()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        AssertFailedKeychainRead("deny", 51);
    }

    [Fact]
    public void LockedKeychain_FailsWithoutRunningDotnet_AndDoesNotFallBackToTheFile()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        AssertFailedKeychainRead("locked", 36);
    }

    [SupportedOSPlatform("macos")]
    private void AssertFailedKeychainRead(string scene, int status)
    {
        WriteKeychain(User, Token);
        File.WriteAllText(Path.Combine(keychain, scene), "");
        WriteTokenFile(User + ":" + Token + "\n", UnixFileMode.UserRead | UnixFileMode.UserWrite);

        (int code, string stdout, string stderr) = RunScript([]);

        string line = "The keychain did not hand out the token (prompt denied or cancelled, keychain locked, or no GUI "
            + "session such as over SSH; security exit " + status + ").";
        Assert.Equal(1, code);
        Assert.Equal([line], stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.DoesNotContain("(prompt denied?)", stderr, StringComparison.Ordinal);
        Assert.True(!File.Exists(dotnetLog) || File.ReadAllText(dotnetLog).Length == 0);
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
        Assert.Equal(User + ":" + Token + "\n", File.ReadAllText(tokenFile));
        Assert.Equal(
            [
                "find-generic-password -s prwatch-github-packages",
                "find-generic-password -s prwatch-github-packages",
                "find-generic-password -s prwatch-github-packages -w",
            ],
            File.ReadAllLines(securityLog));
    }

    [Fact]
    public void Readme_SaysTheRestoreNeedsAGuiSession()
    {
        string[] lines = RepoFiles.Read("README.md").Split('\n');
        int setup = Array.FindIndex(lines, line => line.Contains("Run `scripts/restore.sh` once", StringComparison.Ordinal));
        int end = Array.FindIndex(lines, setup + 1, line => line.Length == 0);

        Assert.True(setup >= 0 && end > setup);
        Assert.Contains(
            lines[setup..end],
            line => line.Contains("GUI session", StringComparison.Ordinal) && line.Contains("SSH", StringComparison.Ordinal));
    }

    [Fact]
    public void Script_ShowsTheAddCommandWithAPrompt_AndWarnsAboutTheFile()
    {
        string text = RepoFiles.Read("scripts/restore.sh");
        string[] lines = text.Split('\n');
        string[] header = lines.TakeWhile(line => line.StartsWith('#')).ToArray();

        Assert.Contains(header, line => line.Contains("security add-generic-password -s prwatch-github-packages -a <user> -T '' -w", StringComparison.Ordinal));
        Assert.Contains(
            lines,
            line => line.Contains("No GitHub Packages token", StringComparison.Ordinal)
                && line.Contains("security add-generic-password -s $SERVICE -a <user> -T '' -w", StringComparison.Ordinal));
        Assert.All(
            lines.Where(line => line.Contains("add-generic-password", StringComparison.Ordinal)),
            line => Assert.Contains("-T ''", line, StringComparison.Ordinal));
        Assert.Contains(header, line => line.Contains("0600 file", StringComparison.Ordinal) && line.Contains("any code", StringComparison.Ordinal));
        Assert.Contains(header, line => line.Contains("did not hand it out", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("group-readable")]
    [InlineData("symlink")]
    [InlineData("no-colon")]
    [InlineData("two-lines")]
    [InlineData("two-lines-no-final-newline")]
    [InlineData("trailing-blank-line")]
    [InlineData("empty")]
    public void TokenFile_Refused_FailsWithoutRunningDotnet(string scene)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        UnixFileMode privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        switch (scene)
        {
            case "group-readable":
                WriteTokenFile(User + ":" + Token + "\n", privateFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                break;
            case "symlink":
                string target = Path.Combine(folder, "elsewhere");
                File.WriteAllText(target, User + ":" + Token + "\n");
                File.SetUnixFileMode(target, privateFile);
                File.CreateSymbolicLink(tokenFile, target);
                break;
            case "no-colon":
                WriteTokenFile(Token + "\n", privateFile);
                break;
            case "two-lines-no-final-newline":
                WriteTokenFile(User + ":" + Token + "\nsecond-line", privateFile);
                break;
            case "trailing-blank-line":
                WriteTokenFile(User + ":" + Token + "\n\n", privateFile);
                break;
            case "empty":
                WriteTokenFile("", privateFile);
                break;
            default:
                WriteTokenFile(User + ":" + Token + "\nsecond line\n", privateFile);
                break;
        }

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.Equal(2, code);
        Assert.False(File.Exists(dotnetLog));
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("integer expression expected", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("unary operator expected", stderr, StringComparison.Ordinal);
        if (scene is "two-lines" or "two-lines-no-final-newline" or "trailing-blank-line" or "empty")
        {
            Assert.Equal("The token file must hold exactly one line <user>:<token>.", stderr.Trim());
        }
    }

    [Theory]
    [InlineData(User, "ghp_a;Password=b")]
    [InlineData(User, "")]
    [InlineData("octo user", Token)]
    [InlineData("octo;Password=x", Token)]
    [InlineData("", Token)]
    public void RefusedValues_FailWithoutRunningDotnet(string user, string token)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(user, token);

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.Equal(2, code);
        Assert.False(File.Exists(dotnetLog));
        if (token.Length > 0)
        {
            Assert.DoesNotContain(token, stdout + stderr, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GloballyExportedVariable_IsWarnedAbout_AndTheStoredTokenIsUsed()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(User, Token);

        (int code, _, string stderr) = RunScript([], new() { ["NuGetPackageSourceCredentials_github"] = "Username=old;Password=old" });

        Assert.True(code == 0, stderr);
        Assert.Contains("remove it from your shell profile", stderr, StringComparison.Ordinal);
        Assert.Contains("cred: Username=" + User + ";Password=" + Token, File.ReadAllLines(dotnetLog));
    }

    [Fact]
    public void MatchingPackage_PassesTheCheck()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(User, Token);

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.True(code == 0, stderr);
        Assert.Equal(PackageBytes, File.ReadAllBytes(PackageIn(DefaultPackages)));
        Assert.DoesNotContain("does not match", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void DifferentBytes_FailWith4_AndRemoveOnlyThatVersionFolder()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(User, Token);
        File.WriteAllBytes(packageBytes, "tampered bytes"u8.ToArray());
        string sibling = Path.Combine(DefaultPackages, "roomkit", "9.9.9");
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "roomkit.9.9.9.nupkg"), "other");

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.Equal(4, code);
        Assert.Contains(MismatchLine, stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(DefaultPackages, "roomkit", Version)));
        Assert.Equal("other", File.ReadAllText(Path.Combine(sibling, "roomkit.9.9.9.nupkg")));
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("other-version")]
    [InlineData("missing")]
    [InlineData("two-lines")]
    [InlineData("one-field")]
    public void BadHashFile_FailsWith4_AndRemovesTheVersionFolder(string scene)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(User, Token);
        string hashFile = Path.Combine(repo, "roomkit.sha256");
        string hash = HashOf(PackageBytes);
        switch (scene)
        {
            case "other-version":
                File.WriteAllText(hashFile, hash + "  RoomKit.0.2.0.nupkg\n");
                break;
            case "missing":
                File.Delete(hashFile);
                break;
            case "two-lines":
                File.WriteAllText(hashFile, hash + "  RoomKit." + Version + ".nupkg\n" + hash + "  RoomKit." + Version + ".nupkg\n");
                break;
            default:
                File.WriteAllText(hashFile, hash + "\n");
                break;
        }

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.Equal(4, code);
        Assert.Contains(MismatchLine, stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(DefaultPackages, "roomkit", Version)));
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void NoRestoredPackage_FailsWith4()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(User, Token);
        File.Delete(packageBytes);

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.Equal(4, code);
        Assert.Contains(MissingLine, stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("folder")]
    [InlineData("matching-folder")]
    public void SymlinkedPackage_FailsWith4_AndTheTargetIsNotTouched(string scene)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(User, Token);
        File.Delete(packageBytes);
        string outside = Path.Combine(folder, "outside");
        Directory.CreateDirectory(outside);
        string target = Path.Combine(outside, "roomkit." + Version + ".nupkg");
        File.WriteAllBytes(target, PackageBytes);
        string versionFolder = Path.Combine(DefaultPackages, "roomkit", Version);
        if (scene == "file")
        {
            Directory.CreateDirectory(versionFolder);
            File.CreateSymbolicLink(PackageIn(DefaultPackages), target);
        }
        else
        {
            if (scene == "folder")
            {
                File.WriteAllBytes(target, "tampered bytes"u8.ToArray());
            }

            Directory.CreateDirectory(Path.GetDirectoryName(versionFolder)!);
            Directory.CreateSymbolicLink(versionFolder, outside);
        }

        byte[] before = File.ReadAllBytes(target);

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.Equal(4, code);
        Assert.Contains(MissingLine, stderr, StringComparison.Ordinal);
        Assert.False(Path.Exists(versionFolder));
        Assert.Equal(before, File.ReadAllBytes(target));
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void NoPin_FailsWith4_AndDeletesNothing()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(User, Token);
        WriteCsproj("    <PackageReference Include=\"RoomKit\" Version=\"" + Version + "\" />\n");
        File.WriteAllBytes(packageBytes, "tampered bytes"u8.ToArray());

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.Equal(4, code);
        Assert.Contains(NoPinLine, stderr, StringComparison.Ordinal);
        Assert.True(File.Exists(PackageIn(DefaultPackages)));
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void FailedRestore_PassesItsCode_WithoutTheCheck()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(User, Token);
        File.WriteAllText(Path.Combine(folder, "dotnet-exit"), "3\n");
        string versionFolder = Path.Combine(DefaultPackages, "roomkit", Version);
        Directory.CreateDirectory(versionFolder);
        File.WriteAllText(PackageIn(DefaultPackages), "tampered");

        (int code, string stdout, string stderr) = RunScript([]);

        Assert.Equal(3, code);
        Assert.DoesNotContain("RoomKit", stderr, StringComparison.Ordinal);
        Assert.Equal("tampered", File.ReadAllText(PackageIn(DefaultPackages)));
        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NuGetPackagesVariable_IsWhereTheCheckReadsAndDeletes(bool matching)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        WriteKeychain(User, Token);
        if (!matching)
        {
            File.WriteAllBytes(packageBytes, "tampered bytes"u8.ToArray());
        }

        string packages = Path.Combine(folder, "nuget-packages");
        string homeFolder = Path.Combine(DefaultPackages, "roomkit", Version);
        Directory.CreateDirectory(homeFolder);
        File.WriteAllBytes(PackageIn(DefaultPackages), "tampered bytes"u8.ToArray());

        (int code, string stdout, string stderr) = RunScript([], new() { ["NUGET_PACKAGES"] = packages });

        Assert.True(File.Exists(PackageIn(DefaultPackages)));
        if (matching)
        {
            Assert.True(code == 0, stderr);
            Assert.Equal(PackageBytes, File.ReadAllBytes(PackageIn(packages)));
        }
        else
        {
            Assert.Equal(4, code);
            Assert.Contains(MismatchLine, stderr, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(packages, "roomkit", Version)));
        }

        Assert.DoesNotContain(Token, stdout + stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_HeaderDescribesTheCheck()
    {
        string[] header = RepoFiles.Read("scripts/restore.sh").Split('\n').TakeWhile(line => line.StartsWith('#')).ToArray();

        Assert.Contains(header, line => line.Contains("roomkit.sha256", StringComparison.Ordinal));
        Assert.Contains(header, line => line.Contains("4 the RoomKit check failed", StringComparison.Ordinal));
    }

    private string DefaultPackages => Path.Combine(home, ".nuget", "packages");

    private static string PackageIn(string packages)
    {
        return Path.Combine(packages, "roomkit", Version, "roomkit." + Version + ".nupkg");
    }

    private static string HashOf(byte[] bytes)
    {
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private void WriteCsproj(string reference)
    {
        File.WriteAllText(
            Path.Combine(repo, "src", "PRWatch", "PRWatch.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n" + reference + "  </ItemGroup>\n</Project>\n");
    }

    private void WriteKeychain(string user, string token)
    {
        File.WriteAllText(Path.Combine(keychain, "user"), user);
        File.WriteAllText(Path.Combine(keychain, "token"), token + "\n");
    }

    [SupportedOSPlatform("macos")]
    private void WriteTokenFile(string text, UnixFileMode mode)
    {
        File.WriteAllText(tokenFile, text);
        File.SetUnixFileMode(tokenFile, mode);
    }

    private void WriteFake(string name, string body)
    {
        string path = Path.Combine(bin, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private (int Code, string Stdout, string Stderr) RunScript(string[] args, Dictionary<string, string>? extra = null)
    {
        ProcessStartInfo start = new("/bin/sh")
        {
            WorkingDirectory = folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Path.Combine(repo, "scripts", "restore.sh"));
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment.Clear();
        start.Environment["PATH"] = bin + ":/usr/bin:/bin";
        start.Environment["HOME"] = home;
        foreach (KeyValuePair<string, string> pair in extra ?? [])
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
            Assert.Fail("restore.sh did not exit within " + ProcessLimit.TotalSeconds + " s");
        }

        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
