using System.Reflection;
using System.Text.RegularExpressions;

namespace PRWatch.Tests;

/// <summary>A test that can't run on a system is skipped with its reason and never just returns, which would count as
/// passed (job 1107, AC-5).</summary>
public sealed class PlatformSkipTests
{
    // An if that asks for the system and whose whole body is a bare return.
    private static readonly Regex SilentReturn = new(
        @"if \((?=[^{;]*(?:OperatingSystem\.Is|RuntimeInformation\.|\bIsSupported\b|HostSystem\.Current))[^{;]*\)\s*\{?\s*return\s*;");

    private static readonly Regex SkipAttribute = new(@"\[(?:NotWindows|Mac)(?:Fact|Theory)\b(?!\(SkipReasons\.\w+\)\])[^\]]*\]");

    [Fact]
    public void NoTestReturnsEarlyBecauseOfTheSystem()
    {
        foreach ((string name, string text) in Sources())
        {
            Assert.False(SilentReturn.IsMatch(text), name + ": " + SilentReturn.Match(text).Value);
        }
    }

    [Fact]
    public void EverySkipForASystem_NamesItsReason()
    {
        int skips = 0;
        foreach ((string name, string text) in Sources())
        {
            Assert.False(SkipAttribute.IsMatch(text), name + ": " + SkipAttribute.Match(text).Value);
            skips += Regex.Count(text, @"\(SkipReasons\.\w+\)\]");
        }

        Assert.True(skips > 0);
        string[] reasons = [.. typeof(SkipReasons).GetFields(BindingFlags.Static | BindingFlags.Public)
            .Select(field => (string)field.GetRawConstantValue()!)];
        Assert.NotEmpty(reasons);
        Assert.All(reasons, reason => Assert.True(reason.Trim().Length > 10, reason));
    }

    /// <summary>The checks above find what they are for.</summary>
    [Fact]
    public void TheChecks_FindASilentReturn_AndASkipWithoutAReason()
    {
        Assert.Matches(SilentReturn, "if (OperatingSystem.IsWindows()) { return; }");
        Assert.Matches(SilentReturn, "if (!OperatingSystem.IsMacOS()\n    || x)\n{\n    return;\n}");
        Assert.Matches(SilentReturn, "if (!FolderHandleWriter.IsSupported)\n    return;");
        Assert.DoesNotMatch(SilentReturn, "if (OperatingSystem.IsWindows()) { return text; }");
        Assert.Matches(SkipAttribute, "[NotWindowsFact]");
        Assert.Matches(SkipAttribute, "[MacTheory(\"\")]");
        Assert.DoesNotMatch(SkipAttribute, "[MacFact(SkipReasons.MacPaths)]");
    }

    private static IEnumerable<(string Name, string Text)> Sources()
    {
        string tests = RepoFiles.PathOf("tests/PRWatch.Tests");
        return Directory.EnumerateFiles(tests, "*.cs")
            .Where(file => Path.GetFileName(file) != nameof(PlatformSkipTests) + ".cs")
            .Select(file => (Path.GetFileName(file), File.ReadAllText(file)));
    }
}
