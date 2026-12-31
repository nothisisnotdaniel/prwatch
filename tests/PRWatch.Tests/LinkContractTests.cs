using System.Text.RegularExpressions;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>AC-4 and AC-5 of the link number (<c>docs/worker-link.md</c>): what the two programs agree on is in
/// <c>Fixtures/link-contract-&lt;number&gt;.txt</c>, one file for each number, and the docs explain the
/// number.</summary>
public sealed class LinkContractTests
{
    private const string Fixtures = "tests/PRWatch.Tests/Fixtures/";

    /// <summary>AC-4. When it fails, raise the number; the text for the new file is where the failure says.</summary>
    [Fact]
    public void TheContract_IsTheOneOfTheNumber()
    {
        string name = FileName(LinkProtocol.Number);
        string actual = LinkContract.Text();
        string expected = File.Exists(RepoFiles.PathOf(Fixtures + name)) ? RepoFiles.Read(Fixtures + name) : "";
        if (actual == expected)
        {
            return;
        }

        string written = Path.Combine(AppContext.BaseDirectory, "link-contract-actual.txt");
        File.WriteAllText(written, actual);
        Assert.Fail("What the page server and the worker send each other is not what " + name + " says. Raise "
            + "LinkProtocol.Number and add " + Fixtures + "link-contract-<the new number>.txt with the text of "
            + written + ". Never change a file of a number that was released: two programs with the same number "
            + "must understand each other. First difference: " + FirstDifference(expected, actual));
    }

    /// <summary>AC-4: also of the numbers before the current one.</summary>
    [Fact]
    public void EveryNumber_HasItsFile()
    {
        Assert.Equal(
            Enumerable.Range(1, LinkProtocol.Number).Select(FileName).Order(StringComparer.Ordinal),
            Directory.GetFiles(RepoFiles.PathOf(Fixtures), "link-contract-*.txt").Select(Path.GetFileName)
                .Order(StringComparer.Ordinal));
    }

    /// <summary>AC-4: the kinds of change that the contract notices, also in a type inside a message.</summary>
    [Theory]
    [InlineData(typeof(Added.Message))]
    [InlineData(typeof(Renamed.Message))]
    [InlineData(typeof(Retyped.Message))]
    [InlineData(typeof(Nullable.Message))]
    [InlineData(typeof(NotRequired.Message))]
    [InlineData(typeof(Inner.Message))]
    public void AChangedMessage_ChangesTheContract(Type changed)
    {
        Assert.Equal(LinkContract.Types(typeof(Today.Message)), LinkContract.Types(typeof(Same.Message)));
        Assert.NotEqual(LinkContract.Types(typeof(Today.Message)), LinkContract.Types(changed));
    }

    /// <summary>AC-5.</summary>
    [Fact]
    public void TheDocs_ExplainTheNumber()
    {
        string link = RepoFiles.Read("docs/worker-link.md");

        Assert.Contains("`LinkProtocol.Number`", link, StringComparison.Ordinal);
        Assert.Contains("`PRWatch-Link`", link, StringComparison.Ordinal);
        Assert.DoesNotContain("always have the same version", Regex.Replace(link, @"\s+", " "),
            StringComparison.Ordinal);
        string[] docs =
        [
            RepoFiles.PathOf("CLAUDE.md"),
            .. Directory.GetFiles(RepoFiles.PathOf("docs"), "*.md", SearchOption.AllDirectories),
        ];
        foreach (string gone in new[] { "other_version", "otherVersionAt", "PRWatch-Version" })
        {
            Assert.All(docs, file => Assert.False(
                File.ReadAllText(file).Contains(gone, StringComparison.Ordinal), file + " names " + gone));
        }
    }

    private static string FileName(int number)
    {
        return "link-contract-" + LinkNumber.Text(number) + ".txt";
    }

    private static string FirstDifference(string expected, string actual)
    {
        string[] before = expected.Split('\n');
        string[] now = actual.Split('\n');
        int line = Enumerable.Range(0, Math.Max(before.Length, now.Length))
            .First(i => before.ElementAtOrDefault(i) != now.ElementAtOrDefault(i));
        return "line " + (line + 1) + " is '" + now.ElementAtOrDefault(line) + "', not '"
            + before.ElementAtOrDefault(line) + "'.";
    }

    // The same message in each holder class, with one change.

    private static class Today
    {
        internal sealed record Message
        {
            public required string Name { get; init; }

            public Part? Part { get; init; }
        }

        internal sealed record Part(int Count);
    }

    private static class Same
    {
        internal sealed record Message
        {
            public required string Name { get; init; }

            public Part? Part { get; init; }
        }

        internal sealed record Part(int Count);
    }

    private static class Added
    {
        internal sealed record Message
        {
            public required string Name { get; init; }

            public Today.Part? Part { get; init; }

            public bool New { get; init; }
        }
    }

    private static class Renamed
    {
        internal sealed record Message
        {
            public required string Title { get; init; }

            public Today.Part? Part { get; init; }
        }
    }

    private static class Retyped
    {
        internal sealed record Message
        {
            public required int Name { get; init; }

            public Today.Part? Part { get; init; }
        }
    }

    private static class Nullable
    {
        internal sealed record Message
        {
            public required string? Name { get; init; }

            public Today.Part? Part { get; init; }
        }
    }

    private static class NotRequired
    {
        internal sealed record Message
        {
            public string Name { get; init; } = "";

            public Today.Part? Part { get; init; }
        }
    }

    private static class Inner
    {
        internal sealed record Message
        {
            public required string Name { get; init; }

            public Part? Part { get; init; }
        }

        internal sealed record Part(long Count);
    }
}
