namespace PRWatch.Tests;

/// <summary>The Windows job of <c>ci.yml</c> and <c>docs/windows.md</c> (job 1107, AC-5, AC-17).</summary>
public sealed class WindowsCiTests
{
    /// <summary>The start command of <c>docs/windows.md</c>, below PRWatch's repo folder;
    /// <see cref="WindowsTwoProgramsTests"/> runs it.</summary>
    internal const string StartCommand = @".\src\PRWatch\bin\Debug\net10.0\PRWatch.exe";

    private const string Checked = "Check the RoomKit package";

    [Fact]
    public void Ci_TestsOnBothSystems_AndNeitherMayFail()
    {
        string ci = RepoFiles.Read(".github/workflows/ci.yml");

        Assert.Equal(["changes", "test", "test-windows", "container"], ReleaseWorkflowTests.JobNames(ci));
        Assert.DoesNotContain("continue-on-error", ci, StringComparison.Ordinal);
        Assert.StartsWith(
            "  test-windows:\n    name: Build and test on Windows\n    needs: changes\n" +
                "    if: needs.changes.outputs.tests == 'true'\n    runs-on: windows-2025\n" +
                "    # GitHub Packages needs a token even to read RoomKit; only the Restore step gets it.\n" +
                "    permissions:\n      contents: read\n      packages: read\n    timeout-minutes: 30\n    steps:\n",
            ReleaseWorkflowTests.Job(ci, "test-windows"),
            StringComparison.Ordinal);
    }

    /// <summary>Each step is the macOS job's, so its limits are too: the token only in Restore, <c>GH_TOKEN</c> only in
    /// the check, <c>-warnaserror</c> and the time limit of a test. Only the check needs a shell and Git's
    /// <c>sha256sum</c>.</summary>
    [Fact]
    public void Ci_WindowsJob_HasTheStepsOfTheMacOsJob()
    {
        string ci = RepoFiles.Read(".github/workflows/ci.yml");
        string mac = ReleaseWorkflowTests.Job(ci, "test");
        string windows = ReleaseWorkflowTests.Job(ci, "test-windows");

        List<string> steps = ReleaseWorkflowTests.StepNames(mac);
        Assert.Equal(["Check out", "Set up .NET 10", "Restore", Checked, "Build", "Test"], steps);
        Assert.Equal(steps, ReleaseWorkflowTests.StepNames(windows));
        foreach (string step in steps.Where(step => step != Checked))
        {
            Assert.Equal(ReleaseWorkflowTests.Step(mac, step).TrimEnd(), ReleaseWorkflowTests.Step(windows, step).TrimEnd());
        }

        Assert.Equal(
            Commands(ReleaseWorkflowTests.Step(mac, Checked)),
            Commands(ReleaseWorkflowTests.Step(windows, Checked)
                .Replace("        shell: bash\n", "", StringComparison.Ordinal)
                .Replace("$(sha256sum \"$package\"", "$(shasum -a 256 \"$package\"", StringComparison.Ordinal)));
    }

    [Fact]
    public void Docs_GiveTheStartCommandThatIsTested_AndTheTokensLimits()
    {
        string text = RepoFiles.Read("docs/windows.md");

        Assert.Contains("\n" + StartCommand + "\n", text, StringComparison.Ordinal);
        Assert.Contains("only the `read:packages` scope", text, StringComparison.Ordinal);
        Assert.Contains("Read-Host -AsSecureString", text, StringComparison.Ordinal);
        Assert.Contains("Remove-Item Env:NuGetPackageSourceCredentials_github", text, StringComparison.Ordinal);
        Assert.Contains("roomkit.sha256", text, StringComparison.Ordinal);
        Assert.Contains("Get-FileHash", text, StringComparison.Ordinal);
        foreach (string option in new[] { PathsCommand.PythonOption, PathsCommand.GitOption, PathsCommand.GhOption })
        {
            Assert.Contains(option, text, StringComparison.Ordinal);
        }

        Assert.Contains("(docs/windows.md)", RepoFiles.Read("README.md"), StringComparison.Ordinal);
        Assert.Contains("(docs/windows.md)", RepoFiles.Read("CLAUDE.md"), StringComparison.Ordinal);
    }

    private static string[] Commands(string step)
    {
        return [.. step.TrimEnd().Split('\n').Where(line => !line.TrimStart().StartsWith('#'))];
    }
}
