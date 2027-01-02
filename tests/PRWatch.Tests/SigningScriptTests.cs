using System.Diagnostics;

namespace PRWatch.Tests;

/// <summary>The release workflow's signing scripts (job 1103, AC-5 and AC-7): <c>signing-cert.sh</c>,
/// <c>signing-keychain.sh</c> and <c>verify-signature.sh</c>, run with <c>/bin/sh</c> in the test's own folder with
/// stand-ins first on <c>PATH</c>. No test reads or changes a keychain; the fingerprint is made up.</summary>
public sealed class SigningScriptTests : IDisposable
{
    private const string Fingerprint = "00112233445566778899aabbccddeeff00112233";

    private const string LoginKeychain = "/a/login.keychain-db";

    private const string SpacedKeychain = "/b/with space.keychain-db";

    private const string Keychain = "/tmp/run/signing.keychain-db";

    /// <summary>The first bytes of a 64-bit Mach-O program, enough for <c>file</c>.</summary>
    private static readonly byte[] MachO =
        [0xCF, 0xFA, 0xED, 0xFE, 0x0C, 0, 0, 1, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>Only ends a script that hangs.</summary>
    private static readonly TimeSpan ProcessLimit = TimeSpan.FromSeconds(60);

    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-signing-").FullName;

    private string Build => Path.Combine(folder, "build");

    public SigningScriptTests()
    {
        Directory.CreateDirectory(Path.Combine(folder, "bin"));
        string scripts = Path.Combine(folder, ".github", "scripts");
        Directory.CreateDirectory(scripts);
        foreach (string name in new[] { "signing-cert.sh", "signing-keychain.sh", "verify-signature.sh" })
        {
            File.WriteAllText(Path.Combine(scripts, name), RepoFiles.Read(".github/scripts/" + name));
        }
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    // --- signing-cert.sh -----------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData(Fingerprint)]
    [InlineData(Fingerprint + "\n")]
    [InlineData("00112233445566778899AABBCCDDEEFF00112233\n")]
    public void Cert_PrintsAValidFingerprint(string text)
    {
        File.WriteAllText(Path.Combine(folder, "signing-cert.sha1"), text);

        (int code, string output, string error) = RunScript("signing-cert.sh", "signing-cert.sha1");

        Assert.Equal(0, code);
        Assert.Equal(text.TrimEnd('\n') + "\n", output);
        Assert.Equal("", error);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Cert_WithoutTheFile_PrintsNothing()
    {
        Assert.Equal((0, "", ""), RunScript("signing-cert.sh", "signing-cert.sha1"));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("00112233445566778899aabbccddeeff0011223\n")]
    [InlineData(Fingerprint + "0")]
    [InlineData(Fingerprint + " ")]
    [InlineData(Fingerprint + "\r\n")]
    [InlineData(Fingerprint + "\n\n")]
    [InlineData("00112233445566778899aabbccddeeff0011223g")]
    [InlineData("0011223344556677889\naabbccddeeff00112233")]
    public void Cert_RefusesAnyOtherText(string text)
    {
        File.WriteAllText(Path.Combine(folder, "signing-cert.sha1"), text);

        (int code, string output, string error) = RunScript("signing-cert.sh", "signing-cert.sha1");

        Assert.Equal(1, code);
        Assert.Equal("", output);
        Assert.Equal("signing-cert.sha1 must be a regular file holding one 40-character SHA-1 fingerprint\n", error);
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("folder")]
    [InlineData("symlink")]
    [InlineData("dangling symlink")]
    public void Cert_RefusesAnythingButARegularFile(string kind)
    {
        string file = Path.Combine(folder, "signing-cert.sha1");
        string real = Path.Combine(folder, "real");
        if (kind == "folder")
        {
            Directory.CreateDirectory(file);
        }
        else
        {
            if (kind == "symlink")
            {
                File.WriteAllText(real, Fingerprint);
            }

            File.CreateSymbolicLink(file, real);
        }

        (int code, string output, _) = RunScript("signing-cert.sh", "signing-cert.sha1");

        Assert.Equal(1, code);
        Assert.Equal("", output);
    }

    // --- signing-keychain.sh -------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Keychain_AddPutsItFirst_AndRemoveKeepsTheOthers()
    {
        WriteSecurity("    \"" + LoginKeychain + "\"\n    \"" + Keychain + "\"\n    \"" + SpacedKeychain + "\"\n");

        Assert.Equal((0, "", ""), RunScript("signing-keychain.sh", "add", Keychain));
        Assert.Equal((0, "", ""), RunScript("signing-keychain.sh", "remove", Keychain));

        Assert.Equal(
            [
                "list-keychains|-d|user|",
                "list-keychains|-d|user|-s|" + Keychain + "|" + LoginKeychain + "|" + SpacedKeychain + "|",
                "list-keychains|-d|user|",
                "list-keychains|-d|user|-s|" + LoginKeychain + "|" + SpacedKeychain + "|",
            ],
            Calls("security"));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("  1) " + Fingerprint + " \"PRWatch Release\" (CSSMERR_TP_NOT_TRUSTED)\n     1 identities found\n", 0)]
    [InlineData("  1) 00112233445566778899AABBCCDDEEFF00112233 \"PRWatch Release\"\n", 0)]
    [InlineData("     0 identities found\n", 1)]
    [InlineData("  1) 1111111111111111111111111111111111111111 \"PRWatch Release\"\n", 1)]
    [InlineData("  1) " + Fingerprint + "00 \"Longer\"\n", 1)]
    public void Keychain_CheckFindsOnlyThePinnedIdentity(string identities, int exit)
    {
        WriteSecurity(identities);

        Assert.Equal((exit, "", ""), RunScript("signing-keychain.sh", "check", Keychain, Fingerprint));
        Assert.Equal(["find-identity|-p|codesigning|" + Keychain + "|"], Calls("security"));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("add")]
    [InlineData("remove")]
    [InlineData("check")]
    public void Keychain_AFailedSecurityCall_FailsAndChangesNothing(string command)
    {
        WriteSecurity("    \"" + LoginKeychain + "\"\n", exit: 1);
        string[] arguments = command == "check" ? [command, Keychain, Fingerprint] : [command, Keychain];

        (int code, string output, string error) = RunScript("signing-keychain.sh", arguments);

        Assert.Equal(1, code);
        Assert.Equal("", output);
        Assert.DoesNotContain(LoginKeychain, error, StringComparison.Ordinal);
        Assert.Single(Calls("security"));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("")]
    [InlineData("add")]
    [InlineData("list|" + Keychain)]
    [InlineData("check|" + Keychain)]
    [InlineData("check|" + Keychain + "|abc")]
    [InlineData("add|" + Keychain + "|extra")]
    public void Keychain_WrongUsage_ExitsTwoWithoutACall(string arguments)
    {
        WriteSecurity("");

        (int code, _, _) = RunScript("signing-keychain.sh", arguments.Split('|', StringSplitOptions.RemoveEmptyEntries));

        Assert.Equal(2, code);
        Assert.Empty(Calls("security"));
    }

    // --- verify-signature.sh -------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData(Fingerprint)]
    [InlineData("00112233445566778899AABBCCDDEEFF00112233\n")]
    public void Verify_AcceptsABuildSignedWithThePinnedCertificate(string fingerprint)
    {
        ArrangeBuild(fingerprint);

        Assert.Equal((0, "", ""), RunScript("verify-signature.sh", Build));

        string leaf = "certificate leaf = H\"" + Fingerprint + "\"";
        Assert.Equal(
            [
                "--verify|--strict|-R=" + leaf + "|" + Build + "/liba.dylib|",
                "--verify|--strict|-R=" + leaf + "|" + Build + "/createdump|",
                "--verify|--strict|-R=identifier \"PRWatch.Worker\" and " + leaf + "|" + Build + "/PRWatch.Worker|",
                "--verify|--strict|-R=identifier \"PRWatch\" and " + leaf + "|" + Build + "/PRWatch|",
            ],
            Calls("codesign").Where(call => call.StartsWith("--verify", StringComparison.Ordinal)));
    }

    /// <summary>One wrong answer of <c>codesign</c> for one file.</summary>
    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("certificate", "PRWatch", "PRWatch is not signed with the certificate in signing-cert.sha1")]
    [InlineData("certificate", "PRWatch.Worker", "PRWatch.Worker is not signed with the certificate in signing-cert.sha1")]
    [InlineData("certificate", "liba.dylib", "liba.dylib is not signed with the certificate in signing-cert.sha1")]
    [InlineData("certificate", "createdump", "createdump is not signed with the certificate in signing-cert.sha1")]
    [InlineData("runtime", "PRWatch", "PRWatch is not signed with the hardened runtime")]
    [InlineData("runtime", "PRWatch.Worker", "PRWatch.Worker is not signed with the hardened runtime")]
    [InlineData("runtime", "liba.dylib", "liba.dylib is not signed with the hardened runtime")]
    [InlineData("runtime", "createdump", "createdump is not signed with the hardened runtime")]
    [InlineData("info", "PRWatch", "codesign can't read the signature of PRWatch")]
    [InlineData("designated", "PRWatch", "PRWatch does not have the pinned designated requirement")]
    [InlineData("designated", "PRWatch.Worker", "PRWatch.Worker does not have the pinned designated requirement")]
    [InlineData("implicit", "PRWatch.Worker", "PRWatch.Worker does not have the pinned designated requirement")]
    [InlineData("requirement", "PRWatch", "codesign can't read the designated requirement of PRWatch")]
    public void Verify_RefusesOneWrongAnswer(string wrong, string file, string message)
    {
        ArrangeBuild(Fingerprint);
        File.WriteAllText(Path.Combine(folder, "wrong"), wrong + " " + file);

        Assert.Equal((1, "", message + "\n"), RunScript("verify-signature.sh", Build));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("PRWatch")]
    [InlineData("PRWatch.Worker")]
    public void Verify_RefusesAMissingOrLinkedProgram(string program)
    {
        ArrangeBuild(Fingerprint);
        string file = Path.Combine(Build, program);
        File.Move(file, Path.Combine(folder, "moved"));
        (int, string, string) refused = (1, "", program + " is missing or not a regular file\n");

        Assert.Equal(refused, RunScript("verify-signature.sh", Build));
        File.CreateSymbolicLink(file, Path.Combine(folder, "moved"));
        Assert.Equal(refused, RunScript("verify-signature.sh", Build));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("tool")]
    [InlineData("wwwroot/PRWatch")]
    [InlineData("wwwroot/lib.dylib")]
    [InlineData(".lib.dylib")]
    public void Verify_RefusesAnyOtherMachOFile(string name)
    {
        ArrangeBuild(Fingerprint);
        File.WriteAllBytes(Path.Combine(Build, name), MachO);

        Assert.Equal((1, "", name + " is a Mach-O file that is not in the signed set\n"), RunScript("verify-signature.sh", Build));
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Verify_RefusesALinkAndANameWithALineBreak()
    {
        ArrangeBuild(Fingerprint);
        string link = Path.Combine(Build, "link");
        File.CreateSymbolicLink(link, "PRWatch.dll");
        Assert.Equal((1, "", "link is not a regular file\n"), RunScript("verify-signature.sh", Build));
        File.Delete(link);

        File.WriteAllBytes(Path.Combine(Build, "PRWatch.dll\n"), MachO);
        Assert.Equal((1, "", "A file name holds a line break\n"), RunScript("verify-signature.sh", Build));
    }

    /// <summary><c>find</c> and <c>file</c> that fail, also after a normal answer; <c>file</c> can exit 0 for a file that
    /// it could not open.</summary>
    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("find", "/usr/bin/find \"$@\"; exit 1", "find failed in ")]
    [InlineData("file", "echo data; exit 1", "file failed for ")]
    [InlineData("file", "echo \"cannot open: Permission denied\"", "file can't read ")]
    [InlineData("file", ":", "file can't read ")]
    public void Verify_RefusesAFailedFindOrFile(string program, string body, string message)
    {
        ArrangeBuild(Fingerprint);
        WriteProgram(program, body + "\n");

        (int code, string output, string error) = RunScript("verify-signature.sh", Build);

        Assert.Equal(1, code);
        Assert.Equal("", output);
        Assert.StartsWith(message, error, StringComparison.Ordinal);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Verify_WithoutTheFingerprint_ChecksNothing_AndABrokenOneFails()
    {
        ArrangeBuild(null);
        Assert.Equal((0, "signing-cert.sha1 is missing; nothing to verify\n", ""), RunScript("verify-signature.sh", Build));

        File.WriteAllText(Path.Combine(folder, "signing-cert.sha1"), "abc\n");
        (int code, _, string error) = RunScript("verify-signature.sh", Build);

        Assert.Equal(1, code);
        Assert.EndsWith("signing-cert.sha1 is invalid\n", error, StringComparison.Ordinal);
        Assert.Empty(Calls("codesign"));
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Verify_NeedsOneExistingFolder()
    {
        ArrangeBuild(Fingerprint);

        Assert.Equal(2, RunScript("verify-signature.sh").Code);
        Assert.Equal(2, RunScript("verify-signature.sh", Build, Build).Code);
        Assert.Equal(1, RunScript("verify-signature.sh", Path.Combine(folder, "none")).Code);
        Assert.Empty(Calls("codesign"));
    }

    /// <summary>The real <c>codesign</c>, only ad hoc and on copies. It refuses them for the pinned certificate; with that
    /// one answer replaced, its own output about the runtime and the designated requirement passes.</summary>
    [MacFact(SkipReasons.MacScripts)]
    public void Verify_ReadsTheRealCodesign()
    {
        ArrangeBuild(Fingerprint);
        File.Delete(Path.Combine(Build, "liba.dylib"));
        File.Delete(Path.Combine(Build, "createdump"));
        foreach (string program in new[] { "PRWatch", "PRWatch.Worker" })
        {
            string file = Path.Combine(Build, program);
            File.WriteAllBytes(file, File.ReadAllBytes("/bin/echo"));
            (int signed, _, string signError) = Run("/usr/bin/codesign",
                "--force", "--options", "runtime", "--timestamp=none", "--sign", "-", "--identifier", program,
                "-r=designated => identifier \"" + program + "\" and certificate leaf = H\"" + Fingerprint + "\"", file);
            Assert.True(signed == 0, signError);
        }

        WriteProgram("codesign", "exec /usr/bin/codesign \"$@\"\n");
        Assert.Equal(
            (1, "", "PRWatch.Worker is not signed with the certificate in signing-cert.sha1\n"),
            RunScript("verify-signature.sh", Build));

        WriteProgram("codesign", "[ \"$1\" != --verify ] || exit 0\nexec /usr/bin/codesign \"$@\"\n");
        Assert.Equal((0, "", ""), RunScript("verify-signature.sh", Build));
    }

    // --- helpers -------------------------------------------------------------------------------------

    /// <summary>A published build, the fingerprint file (null: none) and a <c>codesign</c> that answers as for well
    /// signed files, but for the one wrong answer that the file <c>wrong</c> names.</summary>
    private void ArrangeBuild(string? fingerprint)
    {
        Directory.CreateDirectory(Path.Combine(Build, "wwwroot"));
        foreach (string name in new[] { "PRWatch", "PRWatch.Worker", "createdump", "liba.dylib" })
        {
            File.WriteAllBytes(Path.Combine(Build, name), MachO);
        }

        File.WriteAllText(Path.Combine(Build, "PRWatch.dll"), "MZ");
        File.WriteAllText(Path.Combine(Build, "wwwroot", "index.html"), "<!doctype html>\n");
        if (fingerprint is not null)
        {
            File.WriteAllText(Path.Combine(folder, "signing-cert.sha1"), fingerprint);
        }

        WriteProgram("codesign", "dir='" + folder + "'\nleaf='certificate leaf = H\"" + Fingerprint + "\"'\n" + """
            printf '%s|' "$@" >>"$dir/codesign-calls"
            echo >>"$dir/codesign-calls"
            for last; do :; done
            name=${last##*/}
            wrong=$(cat "$dir/wrong" 2>/dev/null)
            flags='0x10000(runtime)'
            case $1$2 in
                --verify--strict) [ "$wrong" != "certificate $name" ] ;;
                -dv*)
                    [ "$wrong" != "info $name" ] || exit 1
                    [ "$wrong" != "runtime $name" ] || flags='0x2(adhoc)'
                    printf 'Executable=%s\nCodeDirectory v=20500 size=1 flags=%s hashes=5+2 location=embedded\n' "$last" "$flags" >&2 ;;
                -d-r-)
                    case $wrong in
                        "requirement $name") exit 1 ;;
                        "designated $name") echo "designated => identifier \"$name\"" ;;
                        "implicit $name") echo "# designated => identifier \"$name\" and $leaf" ;;
                        *) echo "designated => identifier \"$name\" and $leaf" ;;
                    esac ;;
                *) exit 2 ;;
            esac

            """.ReplaceLineEndings("\n"));
    }

    private void WriteSecurity(string output, int exit = 0)
    {
        File.WriteAllText(Path.Combine(folder, "output"), output);
        WriteProgram("security",
            "printf '%s|' \"$@\" >>'" + folder + "/security-calls'\necho >>'" + folder + "/security-calls'\n"
            + "[ \"$4\" = -s ] || cat '" + folder + "/output'\nexit " + exit + "\n");
    }

    private void WriteProgram(string name, string body)
    {
        string path = Path.Combine(folder, "bin", name);
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private string[] Calls(string program)
    {
        string log = Path.Combine(folder, program + "-calls");
        return File.Exists(log) ? File.ReadAllLines(log) : [];
    }

    private (int Code, string Stdout, string Stderr) RunScript(string script, params string[] arguments)
    {
        return Run("/bin/sh", [".github/scripts/" + script, .. arguments]);
    }

    private (int Code, string Stdout, string Stderr) Run(string program, params string[] arguments)
    {
        ProcessStartInfo start = new(program, arguments)
        {
            WorkingDirectory = folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment.Clear();
        start.Environment["PATH"] = Path.Combine(folder, "bin") + ":/usr/bin:/bin";
        using Process process = Process.Start(start)!;
        process.StandardInput.Close();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(ProcessLimit))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail(program + " did not exit within " + ProcessLimit.TotalSeconds + " s");
        }

        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}
