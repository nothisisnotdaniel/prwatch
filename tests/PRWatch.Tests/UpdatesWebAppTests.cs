using System.Text.RegularExpressions;

namespace PRWatch.Tests;

/// <summary>The Updates block in Settings (job 856, AC-1, AC-5, AC-9, AC-10): <c>index.html</c> and
/// <c>app.js</c> fetched in memory and checked as text (no browser), in the style of ControlRoom's
/// <c>AutoUpdateWebAppTests</c>. The settings route is built from two parts, so no test file holds it.</summary>
public sealed partial class UpdatesWebAppTests
{
    private static readonly string SettingsRoute = "/api/update/" + "settings";

    [Fact]
    public async Task Index_HasTheUpdatesBlock_InSettings_OutsideTheSettingsForm()
    {
        string html = await Fetch("/index.html");

        int settings = html.IndexOf("<details class=\"settings\"", StringComparison.Ordinal);
        int formEnd = html.IndexOf("</form>", settings, StringComparison.Ordinal);
        int block = html.IndexOf("id=\"updates\"", StringComparison.Ordinal);
        int detailsEnd = html.IndexOf("</details>", settings, StringComparison.Ordinal);
        Assert.True(settings >= 0 && formEnd > settings, "settings form");
        Assert.True(block > formEnd && block < detailsEnd, "Updates block after the form, inside Settings");

        string updates = html[block..detailsEnd];
        Assert.Contains(">Updates</h2>", updates, StringComparison.Ordinal);
        Assert.Contains("id=\"updates-installed\"", updates, StringComparison.Ordinal);
        Assert.Matches(AutoUpdateSwitch(), updates);
        Assert.Contains(">Install updates automatically</label>", updates, StringComparison.Ordinal);
        Assert.Contains("<option value=\"stable\">", updates, StringComparison.Ordinal);
        Assert.Contains("<option value=\"develop\">", updates, StringComparison.Ordinal);
        Assert.Contains("id=\"update-channel\"", updates, StringComparison.Ordinal);
        Assert.Contains("id=\"update-interval\"", updates, StringComparison.Ordinal);
        Assert.Contains("id=\"updates-last-check\"", updates, StringComparison.Ordinal);
        Assert.Contains("id=\"updates-next-check\"", updates, StringComparison.Ordinal);
        Assert.Contains("id=\"updates-result\"", updates, StringComparison.Ordinal);
        foreach (string note in new[] { "auto-update-error", "update-channel-error", "update-interval-error" })
        {
            Assert.Contains("id=\"" + note + "\"", updates, StringComparison.Ordinal);
        }

        int intervalStart = updates.IndexOf("id=\"update-interval\"", StringComparison.Ordinal);
        string interval = updates[intervalStart..updates.IndexOf("</select>", intervalStart, StringComparison.Ordinal)];
        string[] values = [.. OptionValue().Matches(interval).Select(match => match.Groups["value"].Value)];
        Assert.Equal(["30", "60", "120", "360", "720"], values);
    }

    [Fact]
    public async Task App_NamesTheRoutes_AndTheFiveIntervals_AndLoadsTheBlock()
    {
        string app = await Fetch("/app.js");

        Assert.Contains("const UpdateRoute = \"/api/update\";", app, StringComparison.Ordinal);
        Assert.Contains("const UpdateSettingsRoute = \"" + SettingsRoute + "\";", app, StringComparison.Ordinal);
        Assert.Contains("const UpdateResultRoute = \"" + PrWatchApp.UpdateResultRoute + "\";", app,
            StringComparison.Ordinal);
        Assert.Contains("const UpdateIntervals = [30, 60, 120, 360, 720];", app, StringComparison.Ordinal);
        Assert.Contains("loadUpdates()", WebAppTests.Body(app, "async function loadHome()"), StringComparison.Ordinal);
        Assert.Contains("addEventListener(\"change\", setAutoUpdate)", app, StringComparison.Ordinal);
        Assert.Contains("addEventListener(\"change\", setUpdateChannel)", app, StringComparison.Ordinal);
        Assert.Contains("addEventListener(\"change\", setUpdateInterval)", app, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", app, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("async function setAutoUpdate()", "autoUpdate: wanted", "data.autoUpdate !== wanted",
        "input.checked = saved;", "UpdateTexts.autoUpdateFailed", "autoUpdateFailed: \"Can't change the update setting. Try again.\",")]
    [InlineData("async function setUpdateChannel()", "channel: wanted", "data.channel !== wanted",
        "select.value = saved;", "UpdateTexts.channelFailed", "channelFailed: \"Can't change the update channel. Try again.\",")]
    [InlineData("async function setUpdateInterval()", "updateInterval: wanted", "data.updateInterval !== wanted",
        "select.value = saved;", "UpdateTexts.intervalFailed", "intervalFailed: \"Can't change the update interval. Try again.\",")]
    public async Task EachSetFunction_PostsOneField_ChecksTheAnswer_AndRevertsWithItsFixedText(
        string signature, string field, string compare, string revert, string text, string textLine)
    {
        string app = await Fetch("/app.js");
        string body = WebAppTests.Body(app, signature);
        string post = WebAppTests.Body(app, "function postUpdateSettings(change)");

        Assert.Contains("authFetch(UpdateSettingsRoute,", post, StringComparison.Ordinal);
        Assert.Contains("method: \"POST\"", post, StringComparison.Ordinal);
        Assert.Contains("body: JSON.stringify(change)", post, StringComparison.Ordinal);
        Assert.Contains("postUpdateSettings({ " + field + " })", body, StringComparison.Ordinal);
        Assert.Contains("if (!response.ok) {", body, StringComparison.Ordinal);
        Assert.Contains(compare, body, StringComparison.Ordinal);
        int catchAt = body.IndexOf("} catch {", StringComparison.Ordinal);
        Assert.True(catchAt > 0, "catch");
        string onError = body[catchAt..];
        Assert.Contains(revert, onError, StringComparison.Ordinal);
        Assert.Contains("note.textContent = " + text + ";", onError, StringComparison.Ordinal);
        Assert.True(onError.IndexOf(revert, StringComparison.Ordinal)
            < onError.IndexOf("note.textContent", StringComparison.Ordinal), "revert before the text");
        AssertEntry(textLine, WebAppTests.Body(app, "const UpdateTexts ="));
    }

    [Fact]
    public async Task App_HasTheFixedTexts_ForChecks_Results_AndFailedLoads()
    {
        string app = await Fetch("/app.js");
        string texts = WebAppTests.Body(app, "const UpdateTexts =");
        string reasons = WebAppTests.Body(app, "const UpdateFailedReasons =");

        foreach (string line in new[]
        {
            "installed: \"Installed: PRWatch \",",
            "loadFailed: \"Can't load the update settings. Try again later.\",",
            "settingsUnreadable: \"Can't read the update setting.\",",
            "lastChecked: \"Last checked \",",
            "notChecked: \"Not checked yet\",",
            "nextCheck: \"Next check due about \",",
            "wakeNote: \" The updater wakes every 15 minutes, so a check can come up to 15 minutes later.\",",
            "resultMissing: \"Last update: none yet.\",",
            "resultRefused: \"Can't read the last update result.\",",
            "resultFolderNotPrivate: \"Can't read the last update result: the data folder must be private (mode 0700). "
                + "Run: chmod 700 \",",
            "resultFolderNotPrivateUnknown: \"Can't read the last update result: the data folder must be private "
                + "(mode 0700). Run chmod 700 on PRWatch's data folder.\",",
            "resultLoadFailed: \"Can't load the last update result.\",",
            "updated: \"Last update: installed \",",
            "failed: \"Last update: \",",
        })
        {
            AssertEntry(line, texts);
        }

        foreach (string reason in new[] { "check", "no_answer", "swap", "bootstrap_failed", "rollback_failed" })
        {
            AssertEntry(reason + ": \"", reasons);
        }

        string checks = WebAppTests.Body(app, "function renderUpdateChecks(lastCheck)");
        Assert.Contains("UpdateTexts.notChecked", checks, StringComparison.Ordinal);
        Assert.Contains("UpdateTexts.lastChecked + formatTime(lastCheck)", checks, StringComparison.Ordinal);
        Assert.Contains("minutes * 60 * 1000", checks, StringComparison.Ordinal);
        Assert.Contains("UpdateTexts.wakeNote", checks, StringComparison.Ordinal);

        string result = WebAppTests.Body(app, "function updateResultText(data)");
        Assert.Contains("data.state === \"missing\"", result, StringComparison.Ordinal);
        Assert.Contains("UpdateTexts.resultMissing", result, StringComparison.Ordinal);
        Assert.Contains("UpdateTexts.resultRefused", result, StringComparison.Ordinal);
        Assert.Contains("data.state === \"folder_not_private\"", result, StringComparison.Ordinal);
        Assert.Contains("UpdateTexts.resultFolderNotPrivate", result, StringComparison.Ordinal);
        string flatResult = Squash(result);
        int folderCase = flatResult.IndexOf(Squash("data.state === \"folder_not_private\""), StringComparison.Ordinal);
        Assert.True(folderCase >= 0, "the folder_not_private case");
        Assert.StartsWith(
            Squash("data.state === \"folder_not_private\") { const folder = updateFolder(data.folder); "
                + "return folder !== null ? UpdateTexts.resultFolderNotPrivate + shellQuote(folder) "
                + ": UpdateTexts.resultFolderNotPrivateUnknown; }"),
            flatResult[folderCase..], StringComparison.Ordinal);
        Assert.Contains(Squash("if (data.state !== \"ok\") { return UpdateTexts.resultRefused;"), flatResult,
            StringComparison.Ordinal);
        Assert.Contains("UpdateTexts.resultLoadFailed", result, StringComparison.Ordinal);
        Assert.Contains("updateVersion(data.version)", result, StringComparison.Ordinal);
        Assert.Contains("updateVersion(data.previous)", result, StringComparison.Ordinal);
        Assert.Contains("textFor(UpdateFailedReasons, data.reason, UpdateFailedFallback)", result,
            StringComparison.Ordinal);

        Assert.Contains("UpdateTexts.resultLoadFailed",
            WebAppTests.Body(app, "async function loadUpdateResult()"), StringComparison.Ordinal);
        Assert.Contains("UpdateTexts.loadFailed",
            WebAppTests.Body(app, "async function loadUpdateSettings()"), StringComparison.Ordinal);
        Assert.Contains("UpdateTexts.settingsUnreadable",
            WebAppTests.Body(app, "function renderUpdateControls(autoUpdate, channel, interval)"),
            StringComparison.Ordinal);
        Assert.Contains(
            "const UpdateVersion = /^[0-9]+\\.[0-9]+\\.[0-9]+(-[0-9A-Za-z.-]+)?$/;", app, StringComparison.Ordinal);
    }

    // --- job 911: the last-check and next-due lines stay empty while the update settings failed to load ------

    /// <summary>The text with all whitespace removed, as <c>WebAppTests.AssertFlat</c> compares it, so no assert
    /// depends on the line breaks or indentation of <c>app.js</c>.</summary>
    private static string Squash(string js) => Regex.Replace(js, "\\s+", "");

    /// <summary>The object body holds <paramref name="entry"/> as an entry of its own: compared without whitespace
    /// and preceded by the body's start or a comma, so <c>failed:</c> never matches inside
    /// <c>resultLoadFailed:</c>.</summary>
    private static void AssertEntry(string entry, string body) =>
        Assert.Matches("(^|,)" + Regex.Escape(Squash(entry)), Squash(body));

    [Fact]
    public async Task ResultLoad_LeavesBothCheckLinesEmpty_AfterTheSettingsFailed()
    {
        string app = await Fetch("/app.js");
        string body = Squash(WebAppTests.Body(app, "async function loadUpdateResult()"));

        Assert.Contains(Squash("const lastCheckLine = document.getElementById(\"updates-last-check\");"), body,
            StringComparison.Ordinal);
        Assert.Contains(Squash("const nextCheckLine = document.getElementById(\"updates-next-check\");"), body,
            StringComparison.Ordinal);

        // The !data branch ends at its first "return;}" (no whitespace): its nested if and else hold no return.
        int failStart = body.IndexOf(Squash("if (!data) {"), StringComparison.Ordinal);
        int failEnd = failStart < 0 ? -1 : body.IndexOf("return;}", failStart, StringComparison.Ordinal);
        Assert.True(failStart >= 0 && failEnd > failStart, "the !data branch");
        string failed = body[failStart..failEnd];
        string success = body[failEnd..];

        // The !data branch: with the flag set both lines are emptied, else the can't-load line shows as before.
        Assert.Contains(Squash(
            "if (updateSettingsFailed) { lastCheckLine.textContent = \"\"; nextCheckLine.textContent = \"\"; "
            + "} else { lastCheckLine.textContent = UpdateTexts.lastCheckFailed; "
            + "nextCheckLine.textContent = \"\"; }"), failed, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(failed, "UpdateTexts\\.lastCheckFailed"));
        Assert.Contains(Squash("result.textContent = UpdateTexts.resultLoadFailed;"), failed, StringComparison.Ordinal);

        // The success path: with the flag set both lines are emptied, else renderUpdateChecks runs as before.
        Assert.Contains(Squash(
            "if (updateSettingsFailed) { lastCheckLine.textContent = \"\"; nextCheckLine.textContent = \"\"; "
            + "} else { renderUpdateChecks(updateLastCheck); }"), success, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(success, "renderUpdateChecks\\("));
        Assert.Contains(Squash("result.textContent = updateResultText(data);"), success, StringComparison.Ordinal);
        Assert.DoesNotContain("renderUpdateChecks(", failed, StringComparison.Ordinal);
        Assert.DoesNotContain("UpdateTexts.lastCheckFailed", success, StringComparison.Ordinal);

        // The settings load runs first, so the flag is set before the result load reads it.
        string updates = WebAppTests.Body(app, "async function loadUpdates()");
        int settings = updates.IndexOf("await loadUpdateSettings();", StringComparison.Ordinal);
        int result = updates.IndexOf("await loadUpdateResult();", StringComparison.Ordinal);
        Assert.True(settings >= 0 && result > settings, "loadUpdateSettings before loadUpdateResult");
    }

    [Fact]
    public async Task SettingsLoad_SetsTheFailedFlag()
    {
        string app = await Fetch("/app.js");
        string body = WebAppTests.Body(app, "async function loadUpdateSettings()");

        // One declaration in the whole file, compared without whitespace.
        Assert.Single(Regex.Matches(Squash(app), Regex.Escape(Squash("let updateSettingsFailed = false;"))));
        Assert.Single(Regex.Matches(Squash(app), Regex.Escape("letupdateSettingsFailed")));

        // Each failure branch (failed fetch; non-OK answer or unreadable JSON) sets the flag beside loadFailed.
        string[] branches = body.Split("return;", StringSplitOptions.None);
        Assert.Equal(3, branches.Length);
        foreach (string branch in branches[..2])
        {
            Assert.Contains("updateSettingsFailed = true;", branch, StringComparison.Ordinal);
            Assert.Contains("showMessage(\"updates-error\", UpdateTexts.loadFailed);", branch, StringComparison.Ordinal);
        }
        Assert.Equal(2, Regex.Matches(body, "updateSettingsFailed = true;").Count);

        // The path with an answer to render clears it before renderUpdateControls.
        string loaded = branches[2];
        int clear = loaded.IndexOf("updateSettingsFailed = false;", StringComparison.Ordinal);
        int render = loaded.IndexOf("renderUpdateControls(", StringComparison.Ordinal);
        Assert.True(clear >= 0 && render > clear, "updateSettingsFailed = false before renderUpdateControls");
        Assert.DoesNotContain("updateSettingsFailed = true;", loaded, StringComparison.Ordinal);
        Assert.DoesNotContain("updateSettingsFailed",
            WebAppTests.Body(app, "function renderUpdateControls(autoUpdate, channel, interval)"),
            StringComparison.Ordinal);
    }

    /// <summary>Job 904 (AC-1, AC-2, AC-4): the 30 s refresh reloads the update result after the token guard, but
    /// never the update settings, and the update result stays out of the calls that decide <c>home-status</c>.</summary>
    [Fact]
    public async Task Refresh_ReloadsTheUpdateResult_NotTheSettings()
    {
        string app = await Fetch("/app.js");
        AssertRefreshChecks(WebAppTests.Body(app, "async function refresh()"));
    }

    /// <summary>Job 960 (AC-2, AC-6): with the second token guard removed in memory the refresh checks fail, so
    /// a change that drops it fails <see cref="Refresh_ReloadsTheUpdateResult_NotTheSettings"/>.</summary>
    [Fact]
    public async Task RefreshChecks_Fail_WithoutTheSecondTokenGuard()
    {
        string app = await Fetch("/app.js");
        string body = Squash(WebAppTests.Body(app, "async function refresh()"));
        string guard = Squash(RefreshGuard + " return; }");

        AssertRefreshChecks(body);
        int second = body.LastIndexOf(guard, StringComparison.Ordinal);
        Assert.True(second > body.IndexOf(guard, StringComparison.Ordinal), "two guards in the real body");
        string withoutSecond = body.Remove(second, guard.Length);

        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertRefreshChecks(withoutSecond));
    }

    private const string RefreshGuard = "if (!hasToken() || tokenViewShown()) {";

    /// <summary>The checks on the <c>refresh()</c> body, compared without whitespace: the token guard before and after the
    /// connection is asked for, then the machines, <c>loadUpdateResult()</c> and <c>loadAllDevices()</c> side
    /// by side, and no load of the update settings.</summary>
    private static void AssertRefreshChecks(string refreshBody)
    {
        string body = Squash(refreshBody);
        string guard = Squash(RefreshGuard);
        string all = Squash("await Promise.all([...machines.map(loadAndRelist), loadUpdateResult(), loadAllDevices()]);");

        Assert.Equal(2, Regex.Count(body, Regex.Escape(guard)));
        int first = body.IndexOf(guard, StringComparison.Ordinal);
        int second = body.IndexOf(guard, first + guard.Length, StringComparison.Ordinal);
        int connection = body.IndexOf("awaitloadConnection();", StringComparison.Ordinal);
        Assert.True(connection > first, "loadConnection() after the first token guard");
        Assert.True(second > connection, "the second token guard after loadConnection()");
        Assert.True(body.IndexOf(all, StringComparison.Ordinal) > second, "the loads after the second token guard");
        Assert.DoesNotContain("loadUpdateSettings()", body, StringComparison.Ordinal);
        Assert.DoesNotContain("loadUpdates()", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Index_InstalledLine_IsNoLiveRegion_AndKeepsItsClassAndText()
    {
        string html = await Fetch("/index.html");
        string tag = StartTag(html, "updates-installed");

        Assert.DoesNotContain("role=\"status\"", tag, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-live", tag, StringComparison.Ordinal);
        Assert.Contains("class=\"updates-line\"", tag, StringComparison.Ordinal);
        int textStart = html.IndexOf(tag, StringComparison.Ordinal) + tag.Length;
        int textEnd = html.IndexOf("</p>", textStart, StringComparison.Ordinal);
        Assert.Equal("Loading…", html[textStart..textEnd]);
    }

    [Fact]
    public async Task Index_KeepsTheOtherLiveRegions()
    {
        string html = await Fetch("/index.html");

        foreach (string id in new[] { "limits-headline", "home-status", "settings-status" })
        {
            Assert.Contains("role=\"status\"", StartTag(html, id), StringComparison.Ordinal);
        }

        // 28 is the role="alert" count on the page before job 905, and job 1090 adds machines-error and paired-error,
        // and job 1113 device-error; a new alert region on the page changes it.
        Assert.Equal(31, Regex.Count(html, "role=\"alert\""));
        foreach (string id in new[] { "updates-error", "auto-update-error", "update-channel-error",
            "update-interval-error", "settings-error" })
        {
            Assert.Contains("role=\"alert\"", StartTag(html, id), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Docs_NameTheFolderNotPrivateState_AndItsText()
    {
        string docs = RepoFiles.Read("docs/updates.md");
        string flat = Regex.Replace(docs, "\\s+", " ");

        Assert.Contains("`folder_not_private`", flat, StringComparison.Ordinal);
        Assert.Contains("\"Can't read the last update result: the data folder must be private (mode 0700). Run: "
            + "chmod 700 '<folder>'\" (no full stop after the closing quote", flat, StringComparison.Ordinal);
        Assert.DoesNotContain("'<folder>'.", flat, StringComparison.Ordinal);
        Assert.Contains("\"Can't read the last update result: the data folder must be private (mode 0700). Run "
            + "chmod 700 on PRWatch's data folder.\"", flat, StringComparison.Ordinal);
        Assert.Contains("`folder`", flat, StringComparison.Ordinal);
        Assert.Contains("no path except `folder` for `folder_not_private`", flat, StringComparison.Ordinal);
        // Job 1003, AC-7: the rule names the control and format character categories.
        Assert.Contains("no Unicode control or format character (`\\p{Cc}`, `\\p{Cf}`", flat,
            StringComparison.Ordinal);
    }

    /// <summary>Job 961, AC-1, AC-2, AC-6: the folder_not_private text names the checked data folder in a
    /// single-quoted <c>chmod 700</c> command.</summary>
    [Fact]
    public async Task App_ChecksAndQuotesTheDataFolder_ForTheFolderNotPrivateText()
    {
        string app = await Fetch("/app.js");
        string texts = WebAppTests.Body(app, "const UpdateTexts =");
        Assert.Contains("Run: chmod 700 \",", texts, StringComparison.Ordinal);
        Assert.Contains("Run chmod 700 on PRWatch's data folder.\",", texts, StringComparison.Ordinal);

        string folder = WebAppTests.Body(app, "function updateFolder(value)").ReplaceLineEndings("\n");
        Assert.Contains("typeof value === \"string\"", folder, StringComparison.Ordinal);
        Assert.Contains("value.startsWith(\"/\")", folder, StringComparison.Ordinal);
        Assert.Contains("value.length <= 1024", folder, StringComparison.Ordinal);
        Assert.Contains("!/[\\p{Cc}\\p{Cf}]/u.test(value)", folder, StringComparison.Ordinal);
        Assert.DoesNotContain("/[\\u0000-\\u001f\\u007f]/", folder, StringComparison.Ordinal);
        Assert.Contains("? value : null", folder, StringComparison.Ordinal);

        string quote = WebAppTests.Body(app, "function shellQuote(value)");
        Assert.Contains("return \"'\" + value.replaceAll(\"'\", \"'\\\\''\") + \"'\";", quote,
            StringComparison.Ordinal);

        string result = WebAppTests.Body(app, "function updateResultText(data)");
        Assert.Contains("updateFolder(data.folder)", result, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", WebAppTests.Body(app, "async function loadUpdateResult()"),
            StringComparison.Ordinal);
    }

    /// <summary>Job 1003, AC-1, AC-5: the regex <c>updateFolder</c> uses refuses a path with a Unicode control
    /// (<c>Cc</c>) or format (<c>Cf</c>) character, bidi marks included, so the page shows the text without the
    /// command. .NET <c>\p{Cc}</c> and <c>\p{Cf}</c> name the same categories as JavaScript's with the <c>/u</c> flag;
    /// every sample is a BMP character, passed as a code point so no test name holds it.</summary>
    [Theory]
    [InlineData(0x202E)]
    [InlineData(0x200B)]
    [InlineData(0x0000)]
    [InlineData(0x001F)]
    [InlineData(0x007F)]
    [InlineData(0x0085)]
    [InlineData(0x00AD)]
    [InlineData(0x200E)]
    [InlineData(0x202A)]
    [InlineData(0x202B)]
    [InlineData(0x202C)]
    [InlineData(0x202D)]
    [InlineData(0x2066)]
    [InlineData(0x2067)]
    [InlineData(0x2068)]
    [InlineData(0x2069)]
    [InlineData(0xFEFF)]
    public async Task UpdateFolder_RefusesControlAndFormatCharacters(int codePoint)
    {
        Regex check = new(await UpdateFolderPattern());

        Assert.Matches(check, "/Users/me/PR" + (char)codePoint + "Watch");
    }

    /// <summary>Job 1003, AC-2, AC-5: plain paths, a quote, a space and non-ASCII letters still pass the regex, so
    /// the page still shows the chmod command for them.</summary>
    [Theory]
    [InlineData("/Users/me/Library/Application Support/PRWatch")]
    [InlineData("/Users/me/it's/PRWatch")]
    [InlineData("/Users/me/my folder/PRWatch")]
    [InlineData("/Users/jürgen/Données")]
    public async Task UpdateFolder_AllowsPlainPaths(string path)
    {
        Regex check = new(await UpdateFolderPattern());

        Assert.DoesNotMatch(check, path);
    }

    /// <summary>The regex literal of <c>updateFolder</c> (between <c>!/</c> and <c>/u.test(value)</c>), pinned to
    /// <c>[\p{Cc}\p{Cf}]</c> so the tests above cannot pass on a different regex.</summary>
    private static async Task<string> UpdateFolderPattern()
    {
        string app = await Fetch("/app.js");
        string folder = Squash(WebAppTests.Body(app, "function updateFolder(value)"));
        int start = folder.IndexOf("!/", StringComparison.Ordinal);
        int end = start < 0 ? -1 : folder.IndexOf("/u.test(value)", start + 2, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "regex literal in updateFolder");
        string pattern = folder[(start + 2)..end];
        Assert.Equal("[\\p{Cc}\\p{Cf}]", pattern);
        return pattern;
    }

    [Fact]
    public async Task Css_StylesTheBlock()
    {
        string css = await Fetch("/prwatch.css");

        Assert.Contains(".updates {", css, StringComparison.Ordinal);
        Assert.Contains(".updates-line {", css, StringComparison.Ordinal);
    }

    private static async Task<string> Fetch(string path)
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();
        return await client.GetStringAsync(path);
    }

    /// <summary>The start tag (<c>&lt;tag …&gt;</c>) of the element whose attributes hold
    /// <c>id="<paramref name="id"/>"</c>.</summary>
    private static string StartTag(string html, string id)
    {
        int at = html.IndexOf("id=\"" + id + "\"", StringComparison.Ordinal);
        Assert.True(at >= 0, "element #" + id);
        int start = html.LastIndexOf('<', at);
        int end = html.IndexOf('>', at);
        return html[start..(end + 1)];
    }

    [GeneratedRegex("<input class=\"switch\" id=\"auto-update\" type=\"checkbox\" role=\"switch\"")]
    private static partial Regex AutoUpdateSwitch();

    [GeneratedRegex("<option value=\"(?<value>[0-9]+)\"")]
    private static partial Regex OptionValue();
}
