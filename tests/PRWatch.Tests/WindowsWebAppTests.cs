using System.Text.Json;

namespace PRWatch.Tests;

/// <summary>The page of a page server on Windows (job 1107), run in node like the page for several machines.</summary>
public sealed partial class UpdatesWebAppTests
{
    private const string OnWindows = """
        said = { remote: false, windows: true };
        fleet = [machine(Laptop, "Laptop", "Anvil", { answer: { reviewsUnavailable: true, gameUnavailable: false },
          prs: [pull("Anvil", { actions: ["review", "consent", "merge", "cancel"] })] })];
        """;

    /// <summary>AC-13: the page says that reviews don't work, still lists the pull request, and every button of it is off,
    /// so none can be used.</summary>
    [Fact]
    public async Task OnWindows_ThePageSaysThatReviewsDontWork_AndEveryActionIsOff()
    {
        JsonElement seen = await OnThePage(OnWindows, """
            await loaded();
            const buttons = $("prs").querySelectorAll("button");
            return { list: shown($("prs")), buttons: buttons.length, off: buttons.filter(one => one.disabled).length,
              posts: posts() };
            """);

        string list = Text(seen, "list");
        Assert.Contains("Reviews and actions don't work on Windows yet.", list, StringComparison.Ordinal);
        Assert.Contains("Title of Anvil", list, StringComparison.Ordinal);
        Assert.DoesNotContain("Game Factory", list, StringComparison.Ordinal);
        Assert.True(seen.GetProperty("buttons").GetInt32() >= 2, list);
        Assert.Equal(seen.GetProperty("buttons").GetInt32(), seen.GetProperty("off").GetInt32());
        Assert.Empty(Lines(seen, "posts"));
    }

    /// <summary>AC-14: a settings file with a Game Factory root gives the same text as <c>paths</c>.</summary>
    [Fact]
    public async Task OnWindows_AGameRootInTheSettings_IsNamedOnThePage()
    {
        JsonElement seen = await OnThePage(OnWindows + "fleet[0].answer.gameUnavailable = true; fleet[0].prs = [];", """
            await loaded();
            return { list: shown($("prs")) };
            """);

        Assert.Contains("The Game Factory doesn't work on Windows yet.", Text(seen, "list"), StringComparison.Ordinal);
    }

    /// <summary>AC-6, AC-16: no text that is shown, nor one that an error brings up, names a script of the Mac, and the
    /// page offers no update.</summary>
    [Fact]
    public async Task OnWindows_NoTextNamesAScript_AndNoUpdateIsOffered()
    {
        JsonElement seen = await OnThePage(OnWindows, """
            await loaded();
            const texts = [RequestErrors, SettingsErrors, SettingsFieldErrors, RootFieldErrors, StatusErrors]
              .flatMap(list => Object.values(list));
            return { page: shown(document.body), scripts: texts.filter(text => text.includes(".sh")),
              commands: document.querySelectorAll(".path-command").filter(isShown).map(shown),
              hidden: ["updates", "limits", "root-game"].filter(id => isShown($(id))),
              missing: ["python_missing", "git_missing", "gh_missing"].map(code => StatusErrors[code]) };
            """);

        Assert.DoesNotContain(".sh", Text(seen, "page"), StringComparison.Ordinal);
        Assert.Empty(Lines(seen, "scripts"));
        Assert.Empty(Lines(seen, "hidden"));
        Assert.All(Lines(seen, "commands"),
            command => Assert.StartsWith(@".\src\PRWatch\bin\Debug\net10.0\PRWatch.Worker.exe paths --", command,
                StringComparison.Ordinal));
        string[] missing = Lines(seen, "missing");
        foreach ((int index, string program, string option) in new[]
        {
            (0, "python", "--python-program"), (1, "git", "--git-program"), (2, "gh", "--gh-program"),
        })
        {
            Assert.StartsWith(program + " was not found", missing[index], StringComparison.Ordinal);
            Assert.Contains("PRWatch.Worker.exe paths " + option + " <file>", missing[index], StringComparison.Ordinal);
        }
    }

    /// <summary>AC-18: without <c>windows</c> in the answer the page is the Mac's: its buttons, sections and commands
    /// stay.</summary>
    [Fact]
    public async Task OnTheMac_ThePageKeepsItsButtonsAndCommands()
    {
        JsonElement seen = await OnThePage(One + "mode = \"local\";", """
            await loaded();
            return { list: shown($("prs")), off: $("prs").querySelectorAll("button").filter(one => one.disabled).length,
              hidden: ["updates", "limits", "root-game"].filter(id => $(id).hidden),
              commands: document.querySelectorAll(".path-command").map(line => line.textContent) };
            """);

        Assert.DoesNotContain("Windows", Text(seen, "list"), StringComparison.Ordinal);
        Assert.Equal(0, seen.GetProperty("off").GetInt32());
        Assert.Empty(Lines(seen, "hidden"));
        Assert.All(Lines(seen, "commands"),
            command => Assert.StartsWith("scripts/launch-agent.sh paths --", command, StringComparison.Ordinal));
    }
}
