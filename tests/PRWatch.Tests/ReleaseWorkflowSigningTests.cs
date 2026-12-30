using System.Text;

namespace PRWatch.Tests;

/// <summary>The signing steps of <c>release.yml</c> (job 1103, AC-1, AC-5, AC-7 and AC-8), run as the runner does on a
/// fake publish folder. <c>security</c> and <c>codesign</c> are stand-ins that log their arguments, so no keychain, no
/// certificate and no search list of this Mac is touched; the fingerprint and both secrets are made up.</summary>
public sealed partial class ReleaseWorkflowTests
{
    private const string SigningCertPath = ".github/scripts/signing-cert.sh";
    private const string SigningKeychainPath = ".github/scripts/signing-keychain.sh";
    private const string VerifySignaturePath = ".github/scripts/verify-signature.sh";

    /// <summary>A made-up fingerprint, and another one.</summary>
    private const string Fingerprint = "00112233445566778899aabbccddeeff00112233";

    private const string OtherFingerprint = "ffeeddccbbaa99887766554433221100ffeeddcc";

    private const string FakeP12 = "made-up p12 bytes";

    private const string FakePassword = "made-up-password";

    private const string LoginKeychain = "/a b/login.keychain-db";

    /// <summary>Every kind of fingerprint file that must fail (<see cref="WriteFingerprint"/>).</summary>
    private static readonly string[] BadFingerprints = ["empty", "short", "long", "not hex", "extra line", "symlink", "folder"];

    private string RunnerTemp => Path.Combine(folder, "runner");

    private string Checkout => Path.Combine(folder, "checkout");

    private string Keychain => Path.Combine(RunnerTemp, "signing.keychain-db");

    public static TheoryData<string> BadFingerprintKinds()
    {
        return [.. BadFingerprints];
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Sign_SignsTheLibrariesAndCreatedumpThenTheWorkerThenTheServer()
    {
        ArrangeSigning(Fingerprint + "\n");

        (int code, string output, string error) = RunSign();

        Assert.True(code == 0, error);
        string common = "--force|--options|runtime|--timestamp=none|--keychain|" + Keychain + "|--sign|" + Fingerprint + "|";
        string publish = Path.Combine(RunnerTemp, "publish");
        List<string> expected = [];
        foreach (string file in new[] { "liba.dylib", "libb.dylib", "createdump" })
        {
            expected.Add(common + Path.Combine(publish, file) + "|");
        }

        // The designated requirement names only the program and the certificate, so it is the same for every version.
        foreach (string program in new[] { "PRWatch.Worker", "PRWatch" })
        {
            expected.Add(common + "--identifier|" + program + "|--entitlements|.github/signing/entitlements.plist|" +
                "-r=designated => identifier \"" + program + "\" and certificate leaf = H\"" + Fingerprint + "\"|" +
                Path.Combine(publish, program) + "|");
        }

        Assert.Equal(expected, CallsOf("codesign"));
        AssertSecretsStayHidden(output + error);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Sign_KeepsThePrivateKeyInAPrivateFileAndATemporaryKeychain()
    {
        ArrangeSigning(Fingerprint);

        (int code, _, string error) = RunSign();

        Assert.True(code == 0, error);
        Assert.Equal(
            [
                "create-keychain", "set-keychain-settings", "unlock-keychain", "list-keychains", "list-keychains", "import",
                "set-key-partition-list", "find-identity",
            ],
            CallsOf("security").Select(call => call.Split('|')[0]));
        // What the stand-in found at the import: the p12's mode and bytes.
        Assert.Equal("-rw-------\n" + FakeP12, File.ReadAllText(Path.Combine(folder, "p12-seen")));
        Assert.False(File.Exists(Path.Combine(RunnerTemp, "signing.p12")));
        Assert.Equal([Keychain, LoginKeychain], SearchList());
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("", FakePassword)]
    [InlineData(FakeP12, "")]
    [InlineData("", "")]
    public void Sign_WithAnEmptySecret_FailsBeforeAnyCall(string p12, string password)
    {
        ArrangeSigning(Fingerprint);

        (int code, _, string error) = RunSign(p12, password);

        Assert.Equal(1, code);
        Assert.Contains("SIGNING_CERT_P12 or SIGNING_CERT_PASSWORD secret is empty", error, StringComparison.Ordinal);
        AssertNoSigningCalls();
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Sign_WithTheSecretsOfAnotherCertificate_FailsBeforeAnyCodesign()
    {
        ArrangeSigning(Fingerprint, identity: OtherFingerprint);

        (int code, string output, string error) = RunSign();

        Assert.Equal(1, code);
        Assert.Contains("no code-signing identity with the fingerprint in signing-cert.sha1", error, StringComparison.Ordinal);
        Assert.Empty(CallsOf("codesign"));
        Assert.False(File.Exists(Path.Combine(RunnerTemp, "signing.p12")));
        AssertSecretsStayHidden(output + error);
    }

    [NotWindowsFact(SkipReasons.MacScripts)]
    public void Sign_WithoutTheFingerprint_OnlyWarns()
    {
        ArrangeSigning(null);

        (int code, string output, string error) = RunSign();
        (int verifyCode, string verifyOutput, _) = RunStep("macos", "Verify signature", SigningEnv());
        (int removeCode, _, _) = RunStep("macos", "Remove signing keychain", SigningEnv());

        Assert.True(code == 0, error);
        Assert.StartsWith("::warning::signing-cert.sha1 is missing", output, StringComparison.Ordinal);
        Assert.Equal(0, verifyCode);
        Assert.Contains("nothing to verify", verifyOutput, StringComparison.Ordinal);
        Assert.Equal(0, removeCode);
        AssertNoSigningCalls();
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [MemberData(nameof(BadFingerprintKinds))]
    public void ABrokenFingerprint_FailsTheSigningAndTheVerifySteps(string kind)
    {
        ArrangeSigning(kind);
        WriteProgram("python3", "printf '%s|' \"$@\" >>'" + folder + "/python3-calls'\n");

        (int sign, _, _) = RunSign();
        (int check, _, _) = RunStep("macos", "Verify signature", SigningEnv());
        (int compare, _, _) = RunStep("verify", "Compare the tarballs", SigningEnv());

        Assert.Equal(1, sign);
        Assert.Equal(1, check);
        Assert.Equal(1, compare);
        AssertNoSigningCalls();
        Assert.Empty(CallsOf("python3"));
    }

    /// <summary>A step that fails halfway leaves no p12, and the last step takes away the keychain and nothing
    /// else.</summary>
    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData("set-keychain-settings")]
    [InlineData("import")]
    [InlineData("set-key-partition-list")]
    [InlineData("codesign")]
    public void AfterAFailedSign_TheP12AndTheKeychainAreGone(string fails)
    {
        ArrangeSigning(Fingerprint);
        File.WriteAllText(Path.Combine(folder, "fails"), fails);

        (int code, string output, string error) = RunSign();

        Assert.NotEqual(0, code);
        Assert.False(File.Exists(Path.Combine(RunnerTemp, "signing.p12")));
        Assert.True(File.Exists(Keychain));
        AssertSecretsStayHidden(output + error);

        (int removeCode, _, string removeError) = RunStep("macos", "Remove signing keychain", SigningEnv());

        Assert.True(removeCode == 0, removeError);
        Assert.False(File.Exists(Keychain));
        Assert.Equal([LoginKeychain], SearchList());
    }

    [Fact]
    public void Secrets_AreOnlyInTheEnvironmentOfTheSignStep()
    {
        string workflow = Workflow();
        string sign = Step(Job(workflow, "macos"), "Sign");

        Assert.StartsWith(
            "      - name: Sign\n        env:\n          SIGNING_CERT_P12: ${{ secrets.SIGNING_CERT_P12 }}\n" +
            "          SIGNING_CERT_PASSWORD: ${{ secrets.SIGNING_CERT_PASSWORD }}\n        run: |\n",
            sign, StringComparison.Ordinal);
        Assert.DoesNotContain("SIGNING_CERT_", workflow.Replace(sign, "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("set -x", sign, StringComparison.Ordinal);
    }

    /// <summary>With the fingerprint the signed files may differ in their signature; without it the call is the one
    /// from before.</summary>
    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData(null, "")]
    [InlineData(Fingerprint, "--signed|")]
    public void Verify_ComparesWithTheOptionOnlyForASignedRelease(string? fingerprint, string option)
    {
        ArrangeSigning(fingerprint);
        WriteProgram("python3", "printf '%s|' \"$@\" >>'" + folder + "/python3-calls'\n");

        (int code, _, string error) = RunStep("verify", "Compare the tarballs", SigningEnv());

        Assert.True(code == 0, error);
        Assert.Equal(
            ["-I|.github/scripts/compare-release.py|" + option +
                "dist/prwatch-0.2.0-osx-arm64.tar.gz|downloaded/prwatch-0.2.0-osx-arm64.tar.gz|"],
            CallsOf("python3"));
    }

    [NotWindowsTheory(SkipReasons.MacScripts)]
    [InlineData(null, "", 0)]
    [InlineData(Fingerprint, "", 0)]
    [InlineData(Fingerprint, "PRWatch.Worker", 1)]
    public void Verify_ChecksTheSignaturesOfTheDownloadedBuild(string? fingerprint, string bad, int exit)
    {
        ArrangeSigning(fingerprint);
        string top = "prwatch-0.2.0-osx-arm64";
        Directory.CreateDirectory(Path.Combine(Checkout, "downloaded"));
        Directory.Move(Path.Combine(RunnerTemp, "publish"), Path.Combine(folder, top));
        (int tar, _, string tarError) = Run(
            ["/usr/bin/tar", "-czf", Path.Combine(Checkout, "downloaded", top + ".tar.gz"), top], "", []);
        Assert.True(tar == 0, tarError);
        WriteVerifyingCodesign(bad);

        (int code, _, string error) = RunStep("verify", "Verify the downloaded signature", SigningEnv());

        Assert.True(code == exit, error);
        if (fingerprint is null)
        {
            Assert.Empty(CallsOf("codesign"));
            return;
        }

        string first = CallsOf("codesign")[0];
        Assert.StartsWith("--verify|--strict|", first, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(RunnerTemp, "downloaded", top) + "/", first, StringComparison.Ordinal);
        Assert.Equal(exit == 0 ? "" : bad + " is not signed with the certificate in signing-cert.sha1\n", error);
    }

    [Fact]
    public void SigningDoc_HoldsTheOneTimeSetup_AndIsInTheIndex()
    {
        string doc = RepoFiles.Read("docs/signing.md");

        foreach (string part in new[]
        {
            "PRWatch Release", "SIGNING_CERT_P12", "SIGNING_CERT_PASSWORD", "signing-cert.sha1", "install --release",
            "**Allow**", "codesign -d -r- \"$HOME/Library/Application Support/PRWatch/server/PRWatch.Worker\"",
        })
        {
            Assert.Contains(part, doc, StringComparison.Ordinal);
        }

        string claude = RepoFiles.Read("CLAUDE.md");
        Assert.Contains("](docs/signing.md)", claude[claude.IndexOf("\n## Docs\n", StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    /// <summary>A checkout with the fingerprint file (null: none), a publish folder and the stand-ins. The temporary
    /// keychain will hold <paramref name="identity"/>.</summary>
    private void ArrangeSigning(string? fingerprint, string identity = Fingerprint)
    {
        string publish = Path.Combine(RunnerTemp, "publish");
        Directory.CreateDirectory(Path.Combine(publish, "wwwroot"));
        Directory.CreateDirectory(Checkout);
        foreach (string file in new[] { "PRWatch", "PRWatch.Worker", "PRWatch.dll", "createdump", "liba.dylib", "libb.dylib", "wwwroot/index.html" })
        {
            File.WriteAllText(Path.Combine(publish, file), "text\n");
        }

        if (fingerprint is not null)
        {
            WriteFingerprint(Checkout, fingerprint);
        }

        File.WriteAllText(Path.Combine(folder, "search-list"), "    \"" + LoginKeychain + "\"\n");
        File.WriteAllText(Path.Combine(folder, "identities"), "  1) " + identity + " \"PRWatch Release\" (CSSMERR_TP_NOT_TRUSTED)\n");
        string log = "dir='" + folder + "'\n[ \"$(cat \"$dir/fails\" 2>/dev/null)\" != \"$1\" ] || fails=yes\n";
        WriteProgram("security", log + """
            printf '%s|' "$@" >>"$dir/security-calls"
            echo >>"$dir/security-calls"
            for last; do :; done
            [ -z "$fails" ] || exit 1
            case $1 in
                create-keychain) : >"$last" ;;
                delete-keychain) rm "$last" ;;
                find-identity) cat "$dir/identities" ;;
                import) { ls -l "$2" | cut -c 1-10; cat "$2"; } >"$dir/p12-seen" ;;
                list-keychains)
                    if [ "$4" != -s ]; then
                        cat "$dir/search-list"
                    else
                        shift 4
                        printf '    "%s"\n' "$@" >"$dir/search-list"
                    fi ;;
            esac

            """.ReplaceLineEndings("\n"));
        WriteProgram("codesign", "dir='" + folder + "'\n" + """
            printf '%s|' "$@" >>"$dir/codesign-calls"
            echo >>"$dir/codesign-calls"
            [ "$(cat "$dir/fails" 2>/dev/null)" != codesign ]

            """.ReplaceLineEndings("\n"));
    }

    /// <summary>A <c>codesign</c> that answers for well signed files, except that it refuses <paramref name="bad"/>.</summary>
    private void WriteVerifyingCodesign(string bad)
    {
        WriteProgram("codesign", "dir='" + folder + "'\nbad='" + bad + "'\nleaf='certificate leaf = H\"" + Fingerprint + "\"'\n" + """
            printf '%s|' "$@" >>"$dir/codesign-calls"
            echo >>"$dir/codesign-calls"
            for last; do :; done
            case $1$2 in
                --verify--strict) [ "${last##*/}" != "$bad" ] ;;
                -dv*) echo 'CodeDirectory v=20500 size=1 flags=0x10000(runtime) hashes=5+2 location=embedded' >&2 ;;
                -d-r-) printf 'designated => identifier "%s" and %s\n' "${last##*/}" "$leaf" ;;
                *) exit 2 ;;
            esac

            """.ReplaceLineEndings("\n"));
    }

    /// <summary>Writes <c>signing-cert.sha1</c> (0600) into <paramref name="target"/>: the text given, or a broken file of
    /// one of the <see cref="BadFingerprints"/>.</summary>
    private void WriteFingerprint(string target, string fingerprint)
    {
        string file = Path.Combine(target, "signing-cert.sha1");
        if (fingerprint == "folder")
        {
            Directory.CreateDirectory(file);
            return;
        }

        string text = fingerprint switch
        {
            "empty" => "",
            "short" => Fingerprint[1..] + "\n",
            "long" => Fingerprint + "0\n",
            "not hex" => Fingerprint[1..] + "g\n",
            "extra line" => Fingerprint + "\n\n",
            "symlink" => Fingerprint + "\n",
            _ => fingerprint,
        };
        string real = fingerprint == "symlink" ? Path.Combine(folder, "real-fingerprint") : file;
        File.WriteAllText(real, text, new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(real, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        if (real != file)
        {
            File.CreateSymbolicLink(file, real);
        }
    }

    private Dictionary<string, string> SigningEnv()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RUNNER_TEMP"] = RunnerTemp,
            ["RELEASE_VERSION"] = "0.2.0",
        };
    }

    private (int Code, string Stdout, string Stderr) RunSign(string p12 = FakeP12, string password = FakePassword)
    {
        Dictionary<string, string> env = SigningEnv();
        env["SIGNING_CERT_P12"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(p12));
        env["SIGNING_CERT_PASSWORD"] = password;
        return RunStep("macos", "Sign", env);
    }

    private string[] SearchList()
    {
        return [.. File.ReadAllLines(Path.Combine(folder, "search-list")).Select(line => line.Trim().Trim('"'))];
    }

    private void AssertNoSigningCalls()
    {
        Assert.Empty(CallsOf("security"));
        Assert.Empty(CallsOf("codesign"));
        Assert.False(File.Exists(Path.Combine(RunnerTemp, "signing.p12")));
    }

    private static void AssertSecretsStayHidden(string printed)
    {
        Assert.DoesNotContain(FakePassword, printed, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeP12, printed, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(FakeP12)), printed, StringComparison.Ordinal);
    }
}
