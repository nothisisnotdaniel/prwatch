using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>The minimal web app: <c>index.html</c>, <c>room.js</c>, <c>app.js</c>, the manifest and RoomKit's shell
/// files, fetched in memory and checked as text (no browser).</summary>
public sealed partial class WebAppTests
{
    private static readonly string[] RoomKitShellFiles = ["/app.css", "/token.js", "/sw.js"];

    [Fact]
    public async Task Root_WithoutToken_ServesIndexWithCspAndTheShellLinks()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/");
        string html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(
            RoomKitApp.ContentSecurityPolicy,
            string.Join(",", response.Headers.GetValues("Content-Security-Policy")));
        Assert.Contains("<meta name=\"color-scheme\" content=\"light dark\">", html, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"stylesheet\" href=\"/app.css\">", html, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"stylesheet\" href=\"/prwatch.css\">", html, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"manifest\" href=\"/manifest.webmanifest\">", html, StringComparison.Ordinal);
        Assert.Equal(
            ["<script src=\"/room.js\" defer></script>", "<script src=\"/token.js\" defer></script>",
                "<script src=\"/app.js\" defer></script>"],
            ScriptTag().Matches(html).Select(match => match.Value));
    }

    [Fact]
    public async Task Index_HasNoInlineCodeOrStyle_AndNoOffOriginUrl()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        string html = await client.GetStringAsync("/");

        Assert.DoesNotMatch(InlineScript(), html);
        Assert.DoesNotContain("<style", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(StyleAttribute(), html);
        Assert.DoesNotMatch(EventAttribute(), html);
        foreach (Match url in UrlAttribute().Matches(html))
        {
            string value = url.Groups["url"].Value;
            Assert.True(value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal), value);
        }

        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Index_ProjectsHelp_NamesFactoryAsAChoice_AndNoSelectionAsEveryProject()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        string html = await client.GetStringAsync("/index.html");

        Match help = ProjectsHelp().Match(html);
        Assert.True(help.Success);
        string text = help.Groups["text"].Value;
        Assert.Contains("None selected: every project", text, StringComparison.Ordinal);
        Assert.Contains("factory", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/app.css")]
    [InlineData("/token.js")]
    [InlineData("/sw.js")]
    [InlineData("/room.js")]
    [InlineData("/app.js")]
    [InlineData("/prwatch.css")]
    [InlineData("/manifest.webmanifest")]
    public async Task ShellFile_Is200(string path)
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void RoomJs_DeclaresEveryValueRoomKitReads()
    {
        string room = RepoFiles.Read("src/PRWatch/wwwroot/room.js");

        Assert.Contains("const TokenKey = \"prwatch-token\";", room, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"const PushAppTexts = \{[^}]*\bhomeScreen: ""[^""]+"",[^}]*\bdenied: ""[^""]+"","), room);
        Assert.Matches(new Regex(@"const CacheVersion = ""v\d+"";"), room);
        Assert.Contains("const CacheName = \"prwatch-shell-\" + CacheVersion;", room, StringComparison.Ordinal);
        Assert.Contains("const Shell = [", room, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"const PushAppTitles = \{[^}]*\bupdated: ""[^""]+"","), room);
        Assert.Matches(new Regex(@"const PushFallbackTitle = ""[^""]+"";"), room);
        Assert.Matches(new Regex(@"const PushDefaultTag = ""[^""]+"";"), room);
        Assert.Matches(new Regex(@"const PushUpdatePrefix = ""[^""]+"";"), room);
    }

    [Fact]
    public async Task Shell_ListsEveryOwnWebFile_AndEveryPathIs200()
    {
        string[] shell = ReadShell();
        string webRoot = RepoFiles.PathOf("src/PRWatch/wwwroot");
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        foreach (string file in Directory.EnumerateFiles(webRoot, "*", SearchOption.AllDirectories))
        {
            string path = "/" + Path.GetRelativePath(webRoot, file).Replace(Path.DirectorySeparatorChar, '/');
            Assert.Contains(path, shell);
        }

        foreach (string path in RoomKitShellFiles.Where(path => path != "/sw.js"))
        {
            Assert.Contains(path, shell);
        }

        foreach (string path in shell)
        {
            using HttpResponseMessage response = await client.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.OK, path);
        }
    }

    [Fact]
    public async Task Manifest_NamesPRWatch_Standalone_AndItsIconsAre200()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using JsonDocument manifest = JsonDocument.Parse(await client.GetStringAsync("/manifest.webmanifest"));
        JsonElement root = manifest.RootElement;

        Assert.Equal("PRWatch", root.GetProperty("name").GetString());
        Assert.Equal("/", root.GetProperty("start_url").GetString());
        Assert.Equal("standalone", root.GetProperty("display").GetString());
        JsonElement[] icons = [.. root.GetProperty("icons").EnumerateArray()];
        Assert.NotEmpty(icons);
        foreach (JsonElement icon in icons)
        {
            string src = icon.GetProperty("src").GetString()!;
            using HttpResponseMessage response = await client.GetAsync(src);
            Assert.True(response.StatusCode == HttpStatusCode.OK, src);
            Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        }
    }

    [Theory]
    [InlineData("assets/icon-1024.png", 1024)]
    [InlineData("src/PRWatch/wwwroot/icons/apple-touch-icon.png", 180)]
    [InlineData("src/PRWatch/wwwroot/icons/icon-192.png", 192)]
    [InlineData("src/PRWatch/wwwroot/icons/icon-512.png", 512)]
    [InlineData("src/PRWatch/wwwroot/icons/favicon-32.png", 32)]
    public void Icons_AreSquareOpaquePngs_OfTheirSize(string relative, int size)
    {
        byte[] png = File.ReadAllBytes(RepoFiles.PathOf(relative));

        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        Assert.Equal(size, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(size, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
        Assert.Equal(8, png[24]);
        Assert.Equal(2, png[25]); // colour type 2: RGB, no alpha channel
    }

    [Fact]
    public void IndexHtml_LinksTheFavicon_AndTheFileExists()
    {
        string index = RepoFiles.Read("src/PRWatch/wwwroot/index.html");

        Assert.Contains("rel=\"icon\"", index, StringComparison.Ordinal);
        Assert.Contains("href=\"/icons/favicon-32.png\"", index, StringComparison.Ordinal);
        Assert.True(File.Exists(RepoFiles.PathOf("src/PRWatch/wwwroot/icons/favicon-32.png")));
    }

    /// <summary>Job 1090, AC-6 and AC-19: the live regions of the connection block are on the page and never hidden, so a
    /// screen reader reads their first text; empty, they take no space. A long name wraps on a phone.</summary>
    [Fact]
    public void ConnectionBlock_IsNeverHidden_AndWraps()
    {
        string index = RepoFiles.Read("src/PRWatch/wwwroot/index.html");
        string css = RepoFiles.Read("src/PRWatch/wwwroot/prwatch.css");

        AssertFlat("<main id=\"home\"> <section class=\"connection\" id=\"connection\">"
            + "<p class=\"connection-line\" id=\"connection-line\" role=\"status\"></p>"
            + "<p class=\"other-version\" id=\"other-version\" role=\"status\"></p>"
            + "<div class=\"pairing\" id=\"pairing\" role=\"status\"></div> </section>", index);
        // No rule takes the block or a region off the page, and the card with its padding comes with the first text.
        Assert.DoesNotMatch(new Regex(@"(connection|pairing|other-version)[^{}]*\{[^}]*(display: none|visibility: hidden)"),
            css);
        Assert.DoesNotContain("padding", Body(css, ".connection"), StringComparison.Ordinal);
        AssertFlat(".pairing:not(:empty) { margin-top: 10px; }", css);
        AssertFlat("max-width: 100%; overflow-wrap: anywhere;", Body(css, ".connection"));
    }

    /// <summary>Job 1183, AC-12: a code runs out after 3 minutes without an answer or 10 in total, so the pairing block
    /// says "within".</summary>
    [Fact]
    public void AppJs_PairingBlock_SaysTheCodeEndsWithin10Minutes()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        AssertFlat("notYours: \"You didn't start this? Then do nothing. The code ends by itself within 10 minutes.\",",
            app);
        Assert.DoesNotContain("after 10 minutes", app, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_LoadsThePageAfterSignIn_WithFixedTexts()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        Assert.Contains("onTokenSaved(loadHome);", app, StringComparison.Ordinal);
        Assert.Contains("hasToken()", app, StringComparison.Ordinal);
        Assert.Contains("showTokenView(false);", app, StringComparison.Ordinal);
        Assert.Contains("node.textContent = text;", app, StringComparison.Ordinal);
    }

    // --- job 426: the page ---------------------------------------------------------------------

    [Fact]
    public async Task Index_HasTheStatusBarSwitchListAndAControlForEverySettingButEnabled()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        string html = await client.GetStringAsync("/");

        Assert.Contains("id=\"status-bar\"", html, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"<input[^>]*\bid=""enabled""[^>]*\btype=""checkbox"""), html);
        Assert.Contains("id=\"prs\"", html, StringComparison.Ordinal);
        Match form = new Regex(@"<form[^>]*\bid=""settings-form""[^>]*>(?<body>.*?)</form>", RegexOptions.Singleline)
            .Match(html);
        Assert.True(form.Success);
        string[] names = [.. new Regex(@"<(?:input|select|textarea)[^>]*\bname=""(?<name>[^""]+)""")
            .Matches(form.Groups["body"].Value).Select(match => match.Groups["name"].Value)];
        // AC-12: one set of root fields per kind, then the shared fields. Job 1083, AC-16: no input for a path.
        string[] expected =
        [
            .. RootKinds.Names.SelectMany(kind => SettingsRules.RootFieldNames.Where(field => field != "path")
                .Select(field => "roots-" + kind + "-" + field)),
            .. SettingsRules.FieldNames.Where(name =>
                name is not ("enabled" or SettingsRules.RootsKey or SettingsRules.ClaudePathKey)),
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("innerHTML")]
    [InlineData("outerHTML")]
    [InlineData("insertAdjacentHTML")]
    [InlineData("document.write")]
    [InlineData("eval")]
    [InlineData("console.")]
    public void AppJs_NeverUsesAnHtmlSinkEvalOrTheConsole(string sink)
    {
        Assert.DoesNotContain(sink, RepoFiles.Read("src/PRWatch/wwwroot/app.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_SetsPrTextThroughTextContent_AndLinksOnlyACheckedGitHubPullUrl()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        Assert.Contains(
            @"const PullUrl = /^https:\/\/github\.com\/[^/]+\/[^/]+\/pull\/[0-9]+$/;", app, StringComparison.Ordinal);
        Assert.Contains("node.textContent = text;", app, StringComparison.Ordinal);
        // The only href is set inside the PullUrl check, with rel noopener noreferrer.
        MatchCollection hrefs = new Regex(@"\.href = (?<value>[^;]+);").Matches(app);
        Match href = Assert.Single(hrefs);
        Assert.Equal("pr.url", href.Groups["value"].Value);
        string before = app[..href.Index];
        int check = before.LastIndexOf("PullUrl.test(pr.url)", StringComparison.Ordinal);
        Assert.True(check > before.LastIndexOf("function ", StringComparison.Ordinal), "href outside the url check");
        Assert.Contains("link.rel = \"noopener noreferrer\";", app, StringComparison.Ordinal);
        Assert.Contains("pr.url.endsWith(\"/pull/\" + String(pr.number))", app, StringComparison.Ordinal);
        Assert.DoesNotContain("setAttribute(", app, StringComparison.Ordinal);
        Assert.Contains("capped(pr.title, MaxTitle)", app, StringComparison.Ordinal);
        Assert.Contains("capped(pr.author, MaxAuthor)", app, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_CallsAuthFetchOnlyWithTheRouteConstants()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");
        Dictionary<string, string> routes = new(StringComparer.Ordinal)
        {
            ["StatusRoute"] = PrWatchApp.StatusRoute,
            ["PrsRoute"] = PrWatchApp.PrsRoute,
            ["SettingsRoute"] = PrWatchApp.SettingsRoute,
            ["ReviewRoute"] = PrWatchApp.ReviewRoute,
            ["MergeRoute"] = PrWatchApp.MergeRoute,
            ["CancelRoute"] = PrWatchApp.CancelRoute,
            ["ChallengeRoute"] = PrWatchApp.ChallengeRoute,
            ["WaitingTapsRoute"] = PrWatchApp.WaitingTapsRoute,
            ["LimitsRoute"] = PrWatchApp.LimitsRoute,
            ["UpdateRoute"] = "/api/update",
            ["UpdateSettingsRoute"] = "/api/update/" + "settings",
            ["UpdateResultRoute"] = PrWatchApp.UpdateResultRoute,
            ["ConnectionRoute"] = PrWatchApp.ConnectionRoute,
            ["AllOffRoute"] = PrWatchApp.AllOffRoute,
            ["DevicesRoute"] = PrWatchApp.DevicesRoute,
            ["StartDeviceRoute"] = PrWatchApp.StartDeviceRoute,
            ["RegisterDeviceRoute"] = PrWatchApp.RegisterDeviceRoute,
            ["RemoveWorkerRoute"] = PrWatchApp.RemoveWorkerRoute,
        };
        foreach (KeyValuePair<string, string> route in routes)
        {
            Assert.Contains("const " + route.Key + " = \"" + route.Value + "\";", app, StringComparison.Ordinal);
        }

        // A route alone, or with the query that names the machine.
        string[] args = [.. new Regex(@"authFetch\((?<arg>[^,)]*?)(?: \+ workerQuery\((?:mine\.)?machine\))?[,)]").Matches(app)
            .Select(match => match.Groups["arg"].Value.Trim())];
        Assert.NotEmpty(args);
        Assert.All(args, arg => Assert.Contains(arg, routes.Keys));
        Assert.Equal(routes.Keys.Order(StringComparer.Ordinal), args.Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AppJs_ShowsANitOnlyRound_AndItsNitCount_FromFixedTextsOnly()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        // The fixed texts and the range the count must keep before it is shown.
        Assert.Contains("  onlyNits: \"only nits\",", app, StringComparison.Ordinal);
        Assert.Contains("  oneNit: \"1 nit goes to the backlog when it merges\",", app, StringComparison.Ordinal);
        Assert.Contains("  manyNits: \" nits go to the backlog when it merges\",", app, StringComparison.Ordinal);
        Assert.Contains("const MaxNits = 20;", app, StringComparison.Ordinal);
        Assert.Contains(
            "return Boolean(round) && round.clean !== true && round.nitsOnly === true\n"
            + "    && Number.isInteger(round.nits) && round.nits >= 1 && round.nits <= MaxNits;",
            Body(app, "function nitsOnly(round)"), StringComparison.Ordinal);

        // The round line says "only nits" in place of "not clean"; "clean" and the good class are unchanged.
        Assert.Contains("round.clean === true ? Texts.clean : nitsOnly(round) ? Texts.onlyNits : Texts.notClean,",
            Body(app, "function roundText(round)"), StringComparison.Ordinal);
        Assert.Contains("if (pr.round && pr.round.clean === true && pr.round.current === true) {\n    round.classList.add(\"good\");",
            app, StringComparison.Ordinal);

        // The nit line only on a nit-only round with a merge tap (today's texts) or one that merges on its own
        // (mergesAlone, the "on its own" texts), built from the fixed texts and the number; else none.
        Assert.Contains("  oneNitAlone: \"1 nit goes to the backlog when it merges on its own\",", app,
            StringComparison.Ordinal);
        Assert.Contains("  manyNitsAlone: \" nits go to the backlog when it merges on its own\",", app,
            StringComparison.Ordinal);
        string text = Body(app, "function nitsText(pr)");
        Assert.Contains("if (!nitsOnly(pr.round)) {\n    return \"\";\n  }\n"
            + "  if (actions.includes(\"merge\")) {\n"
            + "    return pr.round.nits === 1 ? Texts.oneNit : String(pr.round.nits) + Texts.manyNits;\n  }\n"
            + "  if (pr.mergesAlone === true) {\n"
            + "    return pr.round.nits === 1 ? Texts.oneNitAlone : String(pr.round.nits) + Texts.manyNitsAlone;\n"
            + "  }\n  return \"\";", text, StringComparison.Ordinal);
        Assert.Contains("const nits = nitsText(pr);\n  if (nits) {\n    row.append(element(\"p\", \"pr-nits\", nits));",
            app, StringComparison.Ordinal);
        Assert.Contains(".pr-nits,", RepoFiles.Read("src/PRWatch/wwwroot/prwatch.css"), StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_ShowsTheBrakeHint_FromFixedTextsAndTheLocalClockOnly()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        // The fixed texts: the three taps, then the brake's end or the no-time text.
        Assert.Contains("const BrakeWaits = {\n  review: \"Review\",\n  merge: \"Merge\",\n  cancel: \"Cancel\",\n};",
            app, StringComparison.Ordinal);
        Assert.Contains("const BrakeWaitsUntil = \" waits for the brake until \";", app, StringComparison.Ordinal);
        Assert.Contains("const BrakeWaitsNoTime = \" waits for the brake.\";", app, StringComparison.Ordinal);

        // formatBrakeClock: local zero-padded HH:MM, "" for a missing or invalid value.
        Assert.Equal(
            "\n  if (typeof value !== \"string\") {\n    return \"\";\n  }\n"
            + "  const date = new Date(value);\n"
            + "  if (Number.isNaN(date.getTime())) {\n    return \"\";\n  }\n"
            + "  return String(date.getHours()).padStart(2, \"0\") + \":\""
            + " + String(date.getMinutes()).padStart(2, \"0\");",
            Body(app, "function formatBrakeClock(value)"));

        // The hint: a known tap name only, the time when formatBrakeClock gives one, else the no-time text.
        Assert.Equal(
            "\n  const action = brake && typeof brake === \"object\""
            + " ? textFor(BrakeWaits, brake.action, \"\") : \"\";\n"
            + "  if (!action) {\n    return \"\";\n  }\n"
            + "  const clock = formatBrakeClock(brake.until);\n"
            + "  return clock ? action + BrakeWaitsUntil + clock : action + BrakeWaitsNoTime;",
            Body(app, "function brakeWaitText(brake)"));

        // In the row it replaces the "requested, waiting for the next poll" line, through element() (textContent);
        // the base line of a refused review or merge still comes first, and an unused request shows no hint.
        string row = Body(app, "function prRow(pr)");
        Assert.Contains(
            "const brakeWait = brakeWaitText(pr.brakeWait);\n"
            + "  if (pr.requestExpired) {\n"
            + "    row.append(element(\"p\", \"pr-request\", textFor(ExpiredTaps, pr.requestExpired, Fallback)));\n"
            + "  } else if (pr.request && pr.baseRefused === true && pr.request !== \"cancel\") {\n"
            + "    // The base line says why this request starts nothing.\n"
            + "  } else if (pr.request && brakeWait) {\n"
            + "    row.append(element(\"p\", \"pr-request pr-brake\", brakeWait));\n"
            + "  } else if (pr.request && pr.requestUnused === true) {",
            row, StringComparison.Ordinal);
    }

    [Fact]
    public void IndexHtml_BothAutoMergeLabels_NameCleanAndLowNitRounds()
    {
        string html = RepoFiles.Read("src/PRWatch/wwwroot/index.html");

        foreach (string kind in new[] { "claude", "game" })
        {
            Assert.Contains($"<label for=\"field-roots-{kind}-autoMergeTrusted\">"
                + "Merge clean and low-nit rounds of trusted authors on their own</label>", html, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Merge clean rounds of trusted authors", html, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_TapsPostTheRenderedRowsHead_NameItsShortHead_ConfirmConsentAndMerge_AndReload()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        Assert.Contains(
            "const body = { root: pr.root, project: pr.project, number: pr.number, headSha: pr.headSha };", app,
            StringComparison.Ordinal);
        Assert.Contains("if (action === \"consent\") {\n    body.consent = true;", app, StringComparison.Ordinal);
        Assert.Contains("body: JSON.stringify(body),", app, StringComparison.Ordinal);
        Assert.Contains("const ShortSha = 7;", app, StringComparison.Ordinal);
        Assert.Contains("return sha.slice(0, ShortSha);", app, StringComparison.Ordinal);
        Assert.Contains("label + \" · \" + head", app, StringComparison.Ordinal);
        Assert.Contains(
            "const confirm = action === \"consent\" ? Texts.confirmConsent : action === \"merge\" ? confirmMerge(pr.release) : \"\";",
            app, StringComparison.Ordinal);
        Assert.Contains("if (!armedFor(action, pr)) {", app, StringComparison.Ordinal);
        Assert.Contains("button.textContent = confirm + head;", app, StringComparison.Ordinal);
        Match tap = new Regex(@"async function tap\(action, pr, faceId, waiting\) \{(?<body>.*?)\n\}", RegexOptions.Singleline).Match(app);
        Assert.True(tap.Success);
        Assert.EndsWith("await refresh();", tap.Groups["body"].Value.TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_ArmsOneConsentOrMergeButton_ForArmSeconds()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");
        string button = Body(app, "function actionButton(action, pr)");

        // AC-1: one constant, one armed state, and arming replaces the earlier one.
        Assert.Single(Regex.Matches(app, @"const ArmSeconds = 5;"));
        Assert.Single(Regex.Matches(app, @"let armed = null;"));
        Assert.Matches(new Regex(
            @"disarm\(\);\s*armed = \{ machine: pr\.machine, root: pr\.root, project: pr\.project, number: pr\.number,"
            + @"\s*action: action,\s*headSha: pr\.headSha,\s*release: pr\.release === true, until: Date\.now\(\) \+ ArmSeconds \* 1000 \};"), button);

        // AC-2: a timer of ArmSeconds disarms, and the disarm draws the button unarmed.
        Assert.Contains("armTimer = setTimeout(disarm, ArmSeconds * 1000);", button, StringComparison.Ordinal);
        string disarm = Body(app, "function disarm()");
        Assert.Contains("clearTimeout(armTimer);", disarm, StringComparison.Ordinal);
        Assert.Contains("armedButton.isConnected", disarm, StringComparison.Ordinal);
        Assert.Contains("armedButton.classList.remove(\"armed\");", disarm, StringComparison.Ordinal);
        Assert.Contains("delete armedButton.dataset.armed;", disarm, StringComparison.Ordinal);
        Assert.Contains("armedButton.textContent = label + \" · \" + head;", disarm, StringComparison.Ordinal);
        Assert.Contains("const head = shortSha(armed.headSha);", disarm, StringComparison.Ordinal);
        Assert.EndsWith("armed = null;\n  armedButton = null;", disarm.TrimEnd(), StringComparison.Ordinal);

        // AC-3: the second tap sends only on a match of the machine and all four fields inside the window, and clears the
        // state first.
        Assert.Equal(
            "return armed !== null && armed.machine === pr.machine && armed.root === pr.root && armed.project === pr.project\n"
            + "    && armed.number === pr.number && armed.action === action;",
            Body(app, "function armedForPr(action, pr)").Trim());
        Assert.Equal(
            "return armedForPr(action, pr) && armed.headSha === pr.headSha && Date.now() < armed.until;",
            Body(app, "function armedFor(action, pr)").Trim());
        Assert.Contains(
            "      return;\n    }\n    armed = null;\n    armedButton = null;\n    if (armTimer !== null) {\n      clearTimeout(armTimer);\n      armTimer = null;\n    }\n"
            + "    button.disabled = true;\n    tap(action, pr);\n  });",
            button, StringComparison.Ordinal);

        // AC-4: a redraw inside the window draws the matching button armed; another head clears the state.
        Assert.Contains(
            "if (confirm && armedFor(action, pr)) {\n    // A refresh inside the armed window draws the button armed again.\n"
            + "    button.dataset.armed = \"yes\";\n    button.classList.add(\"armed\");\n"
            + "    button.textContent = confirm + head;\n    armedButton = button;\n"
            + "  } else if (confirm && armedForPr(action, pr)) {\n", button, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"\} else if \(confirm && armedForPr\(action, pr\)\) \{\n\s*//[^\n]*\n\s*disarm\(\);\n  \}"),
            button);

        // AC-6: Cancel sends on one tap and never arms.
        Assert.Contains(
            "if (confirm === \"\") {\n      button.disabled = true;\n      tap(action, pr);\n      return;\n    }", button,
            StringComparison.Ordinal);
        Assert.True(button.IndexOf("if (confirm === \"\")", StringComparison.Ordinal)
            < button.IndexOf("armed = {", StringComparison.Ordinal));
        Assert.Single(Regex.Matches(app, @"armed = \{"));
    }

    [Fact]
    public void AppJs_HasAFixedTextForEveryRequestAndSettingsError_AndShowsNoOtherText()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        AssertMapHas(app, "RequestErrors", ["invalid_request", "unknown_pr", "stale_request", "base_refused", "write_failed"]);
        AssertMapHas(app, "SettingsErrors", SettingsErrors.All);
        AssertMapHas(app, "SettingsFieldErrors", [.. SettingsRules.FieldNames, SettingsRules.UnknownKey]);
        Assert.Matches(new Regex(@"const NetworkError = ""[^""]+"";"), app);
        Assert.Matches(new Regex(@"const ErrorFallback = ""[^""]+"";"), app);
        Assert.Contains("textFor(RequestErrors, answer && answer.error, ErrorFallback)", app, StringComparison.Ordinal);
        Assert.Contains("textFor(SettingsErrors, code, ErrorFallback)", app, StringComparison.Ordinal);
        // No response text is ever shown: no .text() read, and every error is looked up in a map.
        Assert.DoesNotContain(".text()", app, StringComparison.Ordinal);
        Assert.DoesNotContain(".message", app, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_ShowsAFixedTextForAnUnusedRequest_ThroughTextContent_InPlaceOfTheWaitingLine()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        Assert.Contains(
            "const RequestUnused = \"The last run did not use this request. Tap again to send it once more.\";",
            app, StringComparison.Ordinal);
        Assert.Contains(
            "  } else if (pr.request && pr.requestUnused === true) {\n"
            + "    row.append(element(\"p\", \"pr-request\", RequestUnused));\n"
            + "  } else if (pr.request) {\n"
            + "    row.append(element(\"p\", \"pr-request\", textFor(Requests, pr.request, Fallback)));\n"
            + "  }",
            app, StringComparison.Ordinal);
        // element() sets its text through textContent only.
        Assert.Contains("node.textContent = text;", app, StringComparison.Ordinal);
    }

    // --- job 504 -----------------------------------------------------------------------------------

    [Fact]
    public void AppJs_ShowsAFailedReview_WithItsReason_ThroughTextContent()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        foreach (string line in new[]
        {
            "reviewFailed: \"Review failed.\"",
            "no_round: \"ended without a finished review\"",
            "retries: \" PRWatch tries once more on its own.\"",
            "waitsForTap: \" PRWatch waits for your tap.\"",
            "reason: \"Reason: \"",
            "row.append(element(\"p\", \"pr-failed\", Texts.reviewFailed + failedNext(pr)));",
            "row.append(element(\"p\", \"pr-reason\", Texts.reason + capped(pr.run.reason, MaxReason)));",
            "return pr.run.willRetry === true ? Texts.retries : Texts.waitsForTap;",
        })
        {
            Assert.Contains(line, app, StringComparison.Ordinal);
        }

        // A long reason wraps within the row.
        Assert.Contains("overflow-wrap: anywhere", RepoFiles.Read("src/PRWatch/wwwroot/prwatch.css"), StringComparison.Ordinal);
    }

    [Fact]
    public void StatusLineAndRootPollsShareOneRuleForMarginAndFontSize()
    {
        string css = RepoFiles.Read("src/PRWatch/wwwroot/prwatch.css");
        List<(string Sel, string Body)> rules = Regex.Matches(css, @"([^{}]+)\{([^}]*)\}")
            .Select(m => (Sel: Regex.Replace(m.Groups[1].Value.Trim(), @"\s+", " "), Body: m.Groups[2].Value))
            .ToList();

        List<(string Sel, string Body)> shared = rules.Where(r => r.Sel == ".status-line, .status-root-polls").ToList();
        Assert.Single(shared);
        Assert.Contains("margin: 4px 0;", shared[0].Body);
        Assert.Contains("font-size: 0.95rem;", shared[0].Body);

        foreach ((string Sel, string Body) r in rules.Where(r => r.Sel is ".status-line" or ".status-root-polls"))
        {
            Assert.DoesNotContain("margin:", r.Body);
            Assert.DoesNotContain("font-size:", r.Body);
        }

        (string Sel, string Body) polls = rules.Single(r => r.Sel == ".status-root-polls");
        Assert.Contains("padding: 0;", polls.Body);
        Assert.Contains("list-style: none;", polls.Body);
        Assert.DoesNotContain("padding: 0", rules.Single(r => r.Sel == ".status-line.warn").Body.Replace("padding: 4px 8px", ""));
        Assert.DoesNotContain(rules, r => r.Sel.Contains(".status-line") && r.Body.Contains("list-style"));
    }

    [Fact]
    public void AppJs_OffersReviewAgain_OnOneTap_WithoutConsent()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        foreach (string line in new[]
        {
            "reviewAgain: \"Review again\"",
            "reviewNow: \"Review now\"",
            "return again ? Texts.reviewAgain : Texts.reviewNow;",
            "const label = action === \"review\" ? reviewLabel(pr) : actionLabel(action, pr.release);",
            "  } else if (action === \"review\") {\n    body.consent = false;\n  }",
            "for (const action of [\"consent\", \"review\", \"merge\", \"cancel\"])",
        })
        {
            Assert.Contains(line, app, StringComparison.Ordinal);
        }

        Assert.Single(app.Split("consent = true").Skip(1));
    }

    [Fact]
    public void AppJs_ShowsAFixedTextForARefusedBase()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        Assert.DoesNotContain("PRWatch reviews only pull requests into main here.", app, StringComparison.Ordinal);
        Assert.DoesNotContain("BaseRefusedFactory", app, StringComparison.Ordinal);
        Assert.Contains("\"PRWatch reviews only pull requests into develop here.", app, StringComparison.Ordinal);
        Assert.Contains(
            "row.append(element(\"p\", \"pr-base\", baseRefusedText(pr)));", app, StringComparison.Ordinal);
        Assert.Contains("\"PRWatch reviews only pull requests into develop or main here.", app, StringComparison.Ordinal);
        Assert.Contains(
            "  if (pr.root === \"game\") {\n    return BaseRefusedGame;\n  }\n"
            + "  return BaseRefusedProject;\n}",
            app, StringComparison.Ordinal);
        Assert.DoesNotContain("pr.base)", app, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_ShowsAFixedTextForAWaitingPr_OrTheFallback_ThroughTextContent()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        Assert.Contains(
            "const Waitings = {\n"
            + "  unreachable: \"Waiting: the repository can't be reached. PRWatch tries again at a later poll.\",\n"
            + "  timeout: \"Waiting: GitHub didn't answer in time. PRWatch tries again at a later poll.\",\n"
            + "  login_check_failed: \"Waiting: the GitHub login check failed. Check `gh auth status`. PRWatch tries again"
            + " at a later poll.\",\n"
            + "  tag_failed: \"Waiting: the tag on GitHub couldn't be read or set. PRWatch tries again at a later"
            + " poll.\",\n"
            + "  root_not_ready: \"Reviews of this root start once its permission lists are pinned\",\n"
            + "};",
            app, StringComparison.Ordinal);
        AssertMapHas(app, "Waitings", PrWaiting.All.Except([PrWaiting.Tagged, PrWaiting.ReviewedElsewhere]));
        // The two texts with a machine's name; the page server sends no name that RemoteForms.IsName refuses.
        AssertFlat("const OtherMachine = \"another machine\";", app);
        AssertFlat(
            "const machine = typeof pr.waitingOn === \"string\" && pr.waitingOn ? pr.waitingOn : OtherMachine;"
            + "if (pr.waiting === \"tagged\") {"
            + "return `Waiting: ${machine} is working on this pull request.`; }"
            + "if (pr.waiting === \"reviewed_elsewhere\") {"
            + "return `Reviewed by ${machine}. Tap Review to review it here too.`; }"
            + "return textFor(Waitings, pr.waiting, Fallback);",
            Body(app, "function waitingText(pr)"));
        AssertFlat("if (showsWaiting(pr)) { row.append(element(\"p\", \"pr-waiting\", waitingText(pr))); }", app);
        // Not beside an expired tap, and no "Tap Review" once that tap is pending.
        AssertFlat(
            "const pending = pr.request && pr.requestUnused !== true;"
            + "return Boolean(pr.waiting) && !pr.requestExpired"
            + "&& !(pr.waiting === \"reviewed_elsewhere\" && pending);",
            Body(app, "function showsWaiting(pr)"));
        Assert.Contains("node.textContent = text;", app, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_HasAFixedTextForEveryStatusCode()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");
        string[] errors = [.. typeof(StatusError).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)];
        Assert.Contains(StatusError.SettingsUnreadable, errors);

        AssertMapHas(app, "StatusErrors", errors);
        AssertMapHas(app, "BrakeReasons", TokenBrake.Reasons);
        AssertMapHas(app, "LoginStates", LoginStatus.LoginStates);
        AssertMapHas(app, "SkipReasons", SkipStatus.Reasons);
        AssertMapHas(app, "RunResults", RunStatus.Results);
        // Also the end of a run that was killed for its tag, while PRWatch goes on.
        AssertFlat("stopped: \"was stopped before it finished\",", app);
        AssertMapHas(app, "Stages", PrRules.Stages);
        AssertMapHas(app, "TestResults", PrRules.TestResults);
        AssertMapHas(app, "Requests", PrRules.Requests);
        Assert.Matches(new Regex(@"settings_unreadable: ""[^""]*defaults are in use and watching is off[^""]*reconnect it, "
            + @"or run `scripts/launch-agent\.sh paths` on the worker's machine[^""]*correct the file, or save the settings "
            + @"below to replace it and then set the paths with that command\."""), app);
        Assert.Matches(new Regex(@"const Fallback = ""[^""]+"";"), app);
        Assert.Contains("brake.holding === true", app, StringComparison.Ordinal);
        Assert.Contains("formatTime(brake.until)", app, StringComparison.Ordinal);
        Assert.Contains("login.expiresSoon === true", app, StringComparison.Ordinal);
        Assert.Contains("formatTime(status && status.lastPoll)", app, StringComparison.Ordinal);
        Assert.Contains("textFor(StatusErrors, error.code, ErrorFallback)", app, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_SwitchPostsOnlyEnabled_AndTheFormOnlyChangedFields()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        AssertFlat("response = await postSettings(machine, { enabled: enabled }, isSigned, \"switch-error\");", app);
        Assert.Contains(
            "document.getElementById(\"enabled\").addEventListener(\"change\", () => toggleEnabled(machines[0]));", app,
            StringComparison.Ordinal);
        AssertFlat("const response = await postSettings(machine, change, isSigned, \"settings-error\");", app);
        AssertFlat("if (JSON.stringify(value) !== JSON.stringify(before)) { changed.push(", app);
        AssertFlat("const changed = changedFields(values);", app);
        AssertFlat("const change = changeOf(changed);", app);
    }

    [Fact]
    public void AppJs_RefreshesEvery30SecondsOnlyWhileVisible()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        Assert.Contains("const RefreshSeconds = 30;", app, StringComparison.Ordinal);
        Assert.Contains("refreshTimer = setInterval(refresh, RefreshSeconds * 1000);", app, StringComparison.Ordinal);
        Assert.Contains("document.addEventListener(\"visibilitychange\", onVisibilityChange);", app,
            StringComparison.Ordinal);
        Match handler = new Regex(@"function onVisibilityChange\(\) \{(?<body>.*?)\n\}", RegexOptions.Singleline)
            .Match(app);
        Assert.True(handler.Success);
        Assert.Equal(
            "if (document.visibilityState === \"visible\") {\n    refresh();\n    startRefresh();\n  } else {\n"
            + "    stopRefresh();\n    disarm();\n  }",
            handler.Groups["body"].Value.Trim());
        Assert.Contains("clearInterval(refreshTimer);", app, StringComparison.Ordinal);
    }

    [Fact]
    public void PrWatchCss_IsMobileFirst_With44pxButtons_AndADarkBlock()
    {
        string css = RepoFiles.Read("src/PRWatch/wwwroot/prwatch.css");

        foreach (Match query in new Regex(@"min-width:\s*(?<px>\d+)px\s*\)").Matches(css))
        {
            Assert.True(int.Parse(query.Groups["px"].Value, System.Globalization.CultureInfo.InvariantCulture) <= 600,
                query.Value);
        }

        Assert.Contains("@media (prefers-color-scheme: dark) {", css, StringComparison.Ordinal);
        Match buttons = new Regex(@"\.action,\s*\.settings-form \.primary \{(?<body>[^}]*)\}").Match(css);
        Assert.True(buttons.Success);
        Assert.Contains("min-height: 44px;", buttons.Groups["body"].Value, StringComparison.Ordinal);
        Assert.DoesNotContain("@import", css, StringComparison.Ordinal);
        Assert.DoesNotContain("url(", css, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("innerHTML")]
    [InlineData("outerHTML")]
    [InlineData("insertAdjacentHTML")]
    [InlineData("eval(")]
    [InlineData("new Function")]
    [InlineData("document.write")]
    [InlineData("XMLHttpRequest")]
    public void AppJs_HasNoUnsafeSink(string sink)
    {
        Assert.DoesNotContain(sink, RepoFiles.Read("src/PRWatch/wwwroot/app.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_FetchesOnlyApiPaths()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        // Only authFetch (which sends the token) and only with a route constant that starts with /api/.
        Assert.DoesNotMatch(new Regex(@"(?<!auth)fetch\("), app);
        MatchCollection calls =
            new Regex(@"authFetch\((?<arg>[^,)]+?)(?: \+ workerQuery\((?:mine\.)?machine\))?[,)]").Matches(app);
        Assert.NotEmpty(calls);
        foreach (Match call in calls)
        {
            string arg = call.Groups["arg"].Value.Trim();
            Match constant = new Regex("const " + Regex.Escape(arg) + @" = ""(?<path>[^""]*)"";").Match(app);
            Assert.True(constant.Success, arg);
            Assert.StartsWith("/api/", constant.Groups["path"].Value, StringComparison.Ordinal);
        }
    }

    // --- job 552: job line, outcome label, release label, rework command and Copy -----------------

    [Fact]
    public void AppJs_HasFixedTextsForTheJobOutcomeReleaseAndCopy()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        foreach (string line in new[]
        {
            "  job: \"job \",",
            "  release: \"release\",",
            "  needsRework: \"needs rework\",",
            "  reviewsReused: \"reviews reused\",",
            "  fullReview: \"full review\",",
            "  copy: \"Copy\",",
            "  copied: \"Copied\",",
            "  copyFailed: \"Copy failed\",",
        })
        {
            Assert.Contains(line, Body(app, "const Texts ="), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AppJs_NamesMergeOnAReleasePr_MergeRelease_AlsoWhenDisarmed()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        // Scope (app.js): Merge on a release PR reads the fixed text "Merge release", in the button and after a disarm.
        Assert.Contains("  mergeRelease: \"Merge release\",", Body(app, "const Texts ="), StringComparison.Ordinal);
        string label = Body(app, "function actionLabel(action, release)");
        Assert.Contains("if (action === \"merge\") {\n    return release === true ? Texts.mergeRelease : Texts.merge;",
            label, StringComparison.Ordinal);
        Assert.Contains("const label = actionLabel(armed.action, armed.release);", Body(app, "function disarm()"),
            StringComparison.Ordinal);
        Assert.Contains("actionLabel(action, pr.release)", Body(app, "function actionButton(action, pr)"),
            StringComparison.Ordinal);
        Assert.Contains("  confirmMergeRelease: \"Tap again to merge release \",", Body(app, "const Texts ="),
            StringComparison.Ordinal);
        Assert.Contains("return release === true ? Texts.confirmMergeRelease : Texts.confirmMerge;",
            Body(app, "function confirmMerge(release)"), StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_ShowsTheJobLine_OnlyForAValidJobId_ThroughTextContent()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");
        string row = Body(app, "function prRow(pr)");

        Assert.Contains(
            "const JobId = /^[0-9]{3,}-[a-z0-9]+(?:-[a-z0-9]+){0,4}(?:\\.[0-9a-f]{12}4[0-9a-f]{3}[89ab][0-9a-f]{15})?$/;",
            app, StringComparison.Ordinal);
        Assert.Contains("return typeof value === \"string\" && JobId.test(value) ? value : null;",
            Body(app, "function jobId(value)"), StringComparison.Ordinal);
        Assert.Contains("const job = jobId(pr.job);", row, StringComparison.Ordinal);
        Assert.Contains("row.append(element(\"p\", \"pr-job\", Texts.job + job));", row, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_ShowsReleaseNextToTheRoundText()
    {
        string row = Body(RepoFiles.Read("src/PRWatch/wwwroot/app.js"), "function prRow(pr)");

        int roundText = row.IndexOf("round.append(element(\"span\", \"\", roundText(pr.round)));", StringComparison.Ordinal);
        int release = row.IndexOf("if (pr.release === true) {", StringComparison.Ordinal);
        int chip = row.IndexOf("round.append(element(\"span\", \"chip chip-release\", Texts.release));",
            StringComparison.Ordinal);
        Assert.True(roundText > 0 && roundText < release && release < chip, "release follows the round text");
        Assert.Contains("row.append(...outcomeNodes(pr));", row, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJs_ShowsAtMostOneOutcome_NeedsReworkFirst_ThenReuseOnlyForACurrentRound()
    {
        string outcome = Body(RepoFiles.Read("src/PRWatch/wwwroot/app.js"), "function outcomeNodes(pr)");

        string[] order =
        [
            "const command = reworkCommand(pr.rework);",
            "if (command !== null) {",
            "box.append(element(\"p\", \"chip chip-rework\", Texts.needsRework));",
            "line.append(element(\"code\", \"\", command));",
            "return [box];",
            "if (!round || round.current !== true || !round.reuse || typeof round.reuse !== \"object\") {",
            "if (round.reuse.reused === true) {",
            "return [element(\"p\", \"pr-outcome chip chip-reused\", Texts.reviewsReused)];",
            "if (round.reuse.reused === false) {",
            "box.append(element(\"p\", \"chip chip-full\", Texts.fullReview));",
            "for (const reason of reasons.slice(0, MaxReuseReasons)) {",
            "box.append(element(\"p\", \"pr-reuse-reason\", capped(reason, MaxReason)));",
        ];
        int at = 0;
        foreach (string step in order)
        {
            int found = outcome.IndexOf(step, at, StringComparison.Ordinal);
            Assert.True(found >= 0, step);
            at = found + step.Length;
        }

        // Each branch returns at most one outcome node: three labels, else nothing.
        Assert.DoesNotContain("textContent =", outcome, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(outcome, @"return \[(box|element\()").Count);
        Assert.Equal(5, Regex.Matches(outcome, @"return \[").Count);
    }

    [Fact]
    public void AppJs_CopiesOnlyTheRebuiltReworkCommand_AndShowsCopyOnlyWithAClipboard()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");
        string rework = Body(app, "function reworkCommand(rework)");
        string copy = Body(app, "function copyButton(command)");
        string outcome = Body(app, "function outcomeNodes(pr)");

        Assert.Contains("const job = jobId(rework.job);", rework, StringComparison.Ordinal);
        Assert.Contains("const command = \"/factory rework \" + job + \" --from-pr\";", rework, StringComparison.Ordinal);
        Assert.Contains("return rework.command === command ? command : null;", rework, StringComparison.Ordinal);

        Assert.Contains(
            "if (!navigator.clipboard || typeof navigator.clipboard.writeText !== \"function\") {\n    return null;\n  }",
            copy, StringComparison.Ordinal);
        Assert.Contains("const button = element(\"button\", \"action action-copy\", Texts.copy);", copy,
            StringComparison.Ordinal);
        Assert.Contains("navigator.clipboard.writeText(command)", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("fetch", copy, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(app, @"clipboard\.writeText\("));
        Assert.Contains("const copy = copyButton(command);\n    if (copy !== null) {\n      line.append(copy);",
            outcome, StringComparison.Ordinal);
    }

    [Fact]
    public void PrWatchCss_StylesTheNewLabels_WithColoursFromTheThemeVariables()
    {
        string css = RepoFiles.Read("src/PRWatch/wwwroot/prwatch.css");

        foreach (string rule in new[] { ".chip-reused {", ".chip-rework,\n.chip-full {", ".pr-command {", ".pr-job," })
        {
            Assert.Contains(rule, css, StringComparison.Ordinal);
        }

        // The Copy button is an .action button: 44 px high.
        Assert.Contains(".pr-command code {", css, StringComparison.Ordinal);
    }

    private static void AssertMapHas(string app, string name, IEnumerable<string> codes)
    {
        Match map = new Regex("const " + Regex.Escape(name) + @" = \{\n(?<body>.*?)\n\};", RegexOptions.Singleline)
            .Match(app);
        Assert.True(map.Success, name);
        foreach (string code in codes)
        {
            Assert.Matches(new Regex(@"(?m)^  " + Regex.Escape(code) + @": ""(?:[^""\\]|\\.)+""(?: \+ (?:\w*Command|""(?:[^""\\]|\\.)*""))*,"),
                map.Groups["body"].Value);
        }
    }

    private static string[] ReadShell()
    {
        string room = RepoFiles.Read("src/PRWatch/wwwroot/room.js");
        Match list = ShellList().Match(room);
        Assert.True(list.Success);
        return [.. QuotedString().Matches(list.Groups["body"].Value).Select(match => match.Groups["value"].Value)];
    }

    private static void AssertFlat(string expected, string actual) =>
        Assert.Contains(Squash(expected), Squash(actual), StringComparison.Ordinal);

    private static string Squash(string js) => Regex.Replace(js, "\\s+", "");

    internal static string Body(string source, string signature)
    {
        Match match = new Regex(Regex.Escape(signature) + @" \{(?<body>.*?)\n\}", RegexOptions.Singleline).Match(source);
        Assert.True(match.Success, signature);
        return match.Groups["body"].Value;
    }

    // --- job 573, AC-12: one settings section per kind, the root label and the root errors -----------

    [Fact]
    public async Task Index_HasOneSettingsSectionPerRootKind_AndARootErrorList()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        string html = await client.GetStringAsync("/index.html");

        foreach (string kind in RootKinds.Names)
        {
            Match section = new Regex(
                @"<fieldset class=""root-settings"" id=""root-" + kind + @""">\s*<legend>(?<label>[^<]+)</legend>"
                + "(?<body>.*?)</fieldset>",
                RegexOptions.Singleline).Match(html);
            Assert.True(section.Success, kind);
            Assert.Equal(RootKinds.Find(kind)!.Label + " root", section.Groups["label"].Value);
            foreach (string field in SettingsRules.RootFieldNames)
            {
                Assert.Contains("id=\"" + (field == "path" ? "value" : "field") + "-roots-" + kind + "-" + field + "\"",
                    section.Groups["body"].Value, StringComparison.Ordinal);
                Assert.Contains("id=\"error-roots-" + kind + "-" + field + "\"", section.Groups["body"].Value,
                    StringComparison.Ordinal);
            }
        }

        Assert.Contains("<ul class=\"status-root-errors\" id=\"status-root-errors\"></ul>", html, StringComparison.Ordinal);
    }

    // --- job 1083: the paths are text ---------------------------------------------------------------

    /// <summary>AC-2, AC-16: each path is text beside the command that changes it, on the worker's machine.</summary>
    [Theory]
    [InlineData("roots-claude-path", "--claude-root &lt;folder&gt;")]
    [InlineData("roots-game-path", "--game-root &lt;folder&gt;")]
    [InlineData("claudePath", "--claude-program &lt;file&gt;")]
    public async Task Index_ShowsAPathAsText_WithTheCommandThatChangesIt(string name, string options)
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        string html = await client.GetStringAsync("/index.html");

        AssertFlat("<div class=\"field\" role=\"group\" aria-labelledby=\"label-" + name + "\">"
            + "<p class=\"field-label\" id=\"label-" + name + "\">", html);
        AssertFlat("<p class=\"path-value\" id=\"value-" + name + "\">not set</p>", html);
        Match command = new Regex("id=\"value-" + name + "\"[^\n]*\\s*<p class=\"field-help\">(?<help>[^<]*)</p>\\s*"
            + "<p class=\"path-command\"><code>(?<code>[^<]*)</code></p>\\s*<p class=\"field-error\" id=\"error-" + name + "\"")
            .Match(html);
        Assert.True(command.Success, name);
        Assert.Equal("scripts/launch-agent.sh paths " + options, command.Groups["code"].Value);
        Assert.Contains("on the worker's machine", command.Groups["help"].Value, StringComparison.Ordinal);
        Assert.Equal(name != "claudePath", command.Groups["help"].Value.Contains(
            "with none instead of the folder to stop watching this root", StringComparison.Ordinal));
        Assert.DoesNotContain("id=\"field-" + name + "\"", html, StringComparison.Ordinal);
    }

    /// <summary>AC-4, AC-16: the page sets the values as text, sends none, and says what to do about each refusal.</summary>
    [Fact]
    public void AppJs_NeverSendsAPath_AndNamesTheCommandInstead()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        AssertFlat("function showPath(name, path) { document.getElementById(\"value-\" + name).textContent = "
            + "typeof path === \"string\" && path !== \"\" ? path : Texts.pathNotSet; }", app);
        AssertFlat("pathNotSet: \"not set\",", app);
        AssertFlat("showPath(\"claudePath\", view.claudePath);", app);
        AssertFlat("showPath(\"roots-\" + kind + \"-path\", root.path);", app);
        string form = Body(app, "function formValues()");
        Assert.DoesNotContain("path", form, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rootField(kind, \"path\")", app, StringComparison.Ordinal);
        Assert.DoesNotContain("field(\"claudePath\")", app, StringComparison.Ordinal);

        Assert.Matches(new Regex(@"paths_only_on_machine: ""[^""]*`scripts/launch-agent\.sh paths` on the worker's machine"), app);
        Assert.Matches(new Regex(@"remote_settings: ""[^""]*can only switch watching off[^""]*switching it on again included[^""]*"
            + @"register a device in Settings"), app);
        foreach (string old in new[] { "Enter the absolute path", "leave it empty", "Check the claude path", "Fix this factory root" })
        {
            Assert.DoesNotContain(old, app, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(old, RepoFiles.Read("src/PRWatch/wwwroot/index.html"), StringComparison.OrdinalIgnoreCase);
        }

        string css = RepoFiles.Read("src/PRWatch/wwwroot/prwatch.css");
        AssertFlat(".path-value, .path-command { margin: 0; overflow-wrap: anywhere; }", css);
    }

    // --- job 882: the last good poll per root ------------------------------------------------------

    /// <summary>AC-2: the status bar has the list of per-root poll lines in place of the single poll line.</summary>
    [Fact]
    public async Task Index_HasTheRootPollList_InPlaceOfTheSinglePollLine()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        string html = await client.GetStringAsync("/index.html");

        Assert.Contains("<ul class=\"status-root-polls\" id=\"status-root-polls\"></ul>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"status-poll\"", html, StringComparison.Ordinal);
        Assert.True(html.IndexOf("id=\"status-login\"", StringComparison.Ordinal)
            < html.IndexOf("id=\"status-root-polls\"", StringComparison.Ordinal));
        Assert.True(html.IndexOf("id=\"status-root-polls\"", StringComparison.Ordinal)
            < html.IndexOf("id=\"status-error\"", StringComparison.Ordinal));
    }

    /// <summary>AC-2, AC-11: one line per kind with a <c>rootPolls</c> or <c>rootErrors</c> entry, in
    /// <c>RootKinds</c> order, with the fixed label and the time only through the 24-hour formatter, "none yet" for
    /// a kind with only an error, and the global line when neither map has an entry; all through
    /// <c>textContent</c>.</summary>
    [Fact]
    public void AppJs_DrawsOneLinePerRootPoll_WithFixedLabels_AndFallsBackToTheGlobalLine()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");
        string render = Body(app, "function renderStatus(machine, status)");

        AssertFlat("rootPoll: \" last poll: \",", app);
        AssertFlat("noRootPoll: \"none yet\",", app);
        AssertFlat("const rootPolls = part(machine, \"status-root-polls\"); rootPolls.replaceChildren();", render);
        AssertFlat("for (const kind of RootKinds) { const polled = Object.prototype.hasOwnProperty.call(polledRoots, kind);",
            render);
        AssertFlat("if (polled || Object.prototype.hasOwnProperty.call(erredRoots, kind)) {", render);
        AssertFlat("const at = polled ? formatClock(polledRoots[kind]) : \"\";", render);
        AssertFlat(
            "rootPolls.append(element(\"li\", \"\", RootLabels[kind] + Texts.rootPoll + (at || Texts.noRootPoll)));",
            render);
        AssertFlat("if (!rootPolls.hasChildNodes()) { const poll = formatTime(status && status.lastPoll);"
            + "rootPolls.append(element(\"li\", \"\", poll ? Texts.lastPoll + poll : Texts.noPoll));",
            render);
        Assert.DoesNotContain("status-poll\"", app);

        string clock = Body(app, "function formatClock(value)");
        AssertFlat("if (typeof value !== \"string\") { return \"\";", clock);
        AssertFlat("if (Number.isNaN(date.getTime())) { return \"\";", clock);
        AssertFlat(
            "return date.toLocaleTimeString([], { hour: \"2-digit\", minute: \"2-digit\", hourCycle: \"h23\" });",
            clock);
    }

    [Fact]
    public void AppJs_ShowsTheRootLabelAndEachFailedRootsFixedText_ThroughTextContent()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        AssertFlat("const RootKinds = [\"claude\", \"game\"];", app);
        Assert.Equal(RootKinds.Names, ["claude", "game"]);
        AssertFlat("const RootLabels = { claude: \"Claude\", game: \"Game\", };", app);
        AssertFlat("meta.append(element(\"span\", \"chip chip-root\", rootLabel(pr.root)));", app);
        AssertFlat(
            "return typeof kind === \"string\" && RootKinds.includes(kind) ? RootLabels[kind] : null;",
            Body(app, "function rootLabel(kind)"));
        AssertFlat(
            "rootErrors.append(element(\"li\", \"\", RootLabels[kind] + Texts.rootError"
            + "+ textFor(StatusErrors, failed.code, ErrorFallback)));",
            app);
        AssertFlat("rootErrors.replaceChildren();", app);
        AssertFlat("node.textContent = text;", Body(app, "function element(tag, className, text)"));
        AssertMapHas(app, "RequestErrors", ["root_not_ready"]);
        AssertFlat(
            "root_not_ready: \"PRWatch does not start reviews of this root yet. Nothing was sent.\",", app);
        Assert.DoesNotContain("Game reviews", app);
        Assert.DoesNotContain("permission lists are pinned", RepoFiles.Read("src/PRWatch/wwwroot/index.html"));
        AssertFlat(".chip-root {", RepoFiles.Read("src/PRWatch/wwwroot/prwatch.css"));
    }

    [Fact]
    public void SentTextShowsAfterAcceptedTap()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");
        string css = RepoFiles.Read("src/PRWatch/wwwroot/prwatch.css");
        Assert.Contains("sent: \"Sent\",", app, StringComparison.Ordinal);
        Assert.Contains("element(\"p\", \"pr-sent\", Texts.sent)", app, StringComparison.Ordinal);
        int tapStart = app.IndexOf("async function tap(", StringComparison.Ordinal);
        int okCheck = app.IndexOf("if (!response.ok)", tapStart, StringComparison.Ordinal);
        int assign = app.IndexOf("sent = { root: pr.root, project", tapStart, StringComparison.Ordinal);
        int refresh = app.IndexOf("await refresh();", tapStart, StringComparison.Ordinal);
        Assert.True(okCheck > 0 && okCheck < assign && assign < refresh);
        Assert.Contains("sent.headSha === pr.headSha", app, StringComparison.Ordinal);
        Assert.Contains("else if (isSent(pr))", app, StringComparison.Ordinal);
        Assert.Contains("if (!match || match.request)", app, StringComparison.Ordinal);
        Assert.Contains("clearSentIfDone(machine, prs);", app, StringComparison.Ordinal);
        Assert.DoesNotContain("action ===", app[okCheck..refresh], StringComparison.Ordinal);
        Assert.Contains(".pr-sent", css, StringComparison.Ordinal);
        Assert.Contains("prefers-color-scheme: dark", css, StringComparison.Ordinal);
    }

    // --- job 601: the Limits panel ------------------------------------------------------------------

    /// <summary>AC-5: <c>GET /api/limits</c> is behind the bearer.</summary>
    [Fact]
    public async Task Limits_WithoutToken_Is401()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(PrWatchApp.LimitsRoute);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>AC-5: with the token, the panel is computed at the fake clock's now from the stored status, the
    /// ledger file and the settings.</summary>
    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Limits_WithToken_IsTheHeadlineBrakesAndBlockers_FromStatusLedgerAndSettings()
    {
        using PrWatchFactory factory = new();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        DateTimeOffset oldest = now.AddDays(-6);
        string data = factory.CreateDataFolder();
        Status status = new()
        {
            Skipped = [new SkipStatus { Root = RootKinds.Claude, Project = "Times", Reason = SkipStatus.JobActive }],
        };
        File.WriteAllBytes(Path.Combine(data, "status.json"),
            JsonSerializer.SerializeToUtf8Bytes(status, PrWatchJson.FileOptions));
        Dictionary<string, LedgerEntry[]> ledger = new(StringComparer.Ordinal)
        {
            ["entries"] =
            [
                Ended(oldest, 20),
                Ended(now.AddDays(-4), 20),
                Ended(now.AddDays(-2), 0.13),
            ],
        };
        File.WriteAllBytes(Path.Combine(data, UsageLedger.FileName),
            JsonSerializer.SerializeToUtf8Bytes(ledger, PrWatchJson.FileOptions));
        using (HttpClient anonymous = factory.CreateClient())
        {
            using HttpResponseMessage health = await anonymous.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        using HttpClient client = factory.CreateTokenClient();
        using (HttpResponseMessage saved = await client.PostAsync(PrWatchApp.SettingsRoute,
            new StringContent("{\"brakeSevenDayUsd\":40}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }

        using HttpResponseMessage response = await client.GetAsync(PrWatchApp.LimitsRoute);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement root = document.RootElement;
        Assert.Equal(["headline", "brakes", "blockers"], root.EnumerateObject().Select(property => property.Name));
        JsonElement headline = root.GetProperty("headline");
        Assert.Equal("off", headline.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, headline.GetProperty("reason").ValueKind);
        JsonElement[] brakes = [.. root.GetProperty("brakes").EnumerateArray()];
        Assert.Equal(TokenBrake.Reasons, brakes.Select(brake => brake.GetProperty("reason").GetString()));
        Assert.All(brakes, brake => Assert.Equal(["reason", "value", "threshold", "holding", "until"],
            brake.EnumerateObject().Select(property => property.Name)));
        JsonElement cost = brakes[4];
        Assert.Equal(40.13, cost.GetProperty("value").GetDouble());
        Assert.Equal(40, cost.GetProperty("threshold").GetDouble());
        Assert.True(cost.GetProperty("holding").GetBoolean());
        Assert.Equal(JsonSerializer.Serialize(oldest.AddDays(7), PrWatchJson.Options),
            "\"" + cost.GetProperty("until").GetString() + "\"");
        Assert.Equal(JsonValueKind.Null, brakes[0].GetProperty("value").ValueKind);
        Assert.Equal(0, brakes[5].GetProperty("value").GetDouble());
        Assert.Equal(3, brakes[5].GetProperty("threshold").GetDouble());
        Assert.Equal(
            """[{"code":"off","root":null,"project":null,"reason":null},"""
                + """{"code":"skipped","root":"claude","project":"Times","reason":"job_active"}]""",
            root.GetProperty("blockers").GetRawText());
    }

    /// <summary>AC-7: the served page has the panel above the PR list and runs per hour up to 60.</summary>
    [Fact]
    public async Task Index_HasTheLimitsPanelAboveThePrs_AndRunsPerHourUpTo60()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        string html = await client.GetStringAsync("/");

        foreach (string id in new[] { "limits", "limits-headline", "limits-brakes", "limits-blockers" })
        {
            Assert.Contains("id=\"" + id + "\"", html, StringComparison.Ordinal);
        }

        Assert.Matches(new Regex(@"<section[^>]*\bid=""limits"""), html);
        Assert.True(html.IndexOf("id=\"limits\"", StringComparison.Ordinal)
            < html.IndexOf("id=\"prs\"", StringComparison.Ordinal));
        Assert.Matches(new Regex(@"<input id=""field-brakeRunsPerHour""[^>]*\bmin=""1"" max=""60"""), html);
    }

    /// <summary>AC-7: <c>loadLimits</c> fetches through <c>LimitsRoute</c> on every refresh, and every code has a
    /// fixed text.</summary>
    [Fact]
    public void AppJs_LoadsTheLimits_AndHasAFixedTextForEveryCode()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");

        Assert.Contains("const LimitsRoute = \"/api/limits\";", app, StringComparison.Ordinal);
        int load = app.IndexOf("async function loadLimits(machine)", StringComparison.Ordinal);
        Assert.True(load > 0);
        Assert.Contains("authFetch(LimitsRoute + workerQuery(machine), { cache: \"no-store\" })", app[load..],
            StringComparison.Ordinal);
        Assert.Contains("Promise.all([loadLimits(machine), loadStatus(machine), loadPrs(machine)])", app,
            StringComparison.Ordinal);
        AssertMapKeys(app, "LimitStates", Limits.States);
        AssertMapKeys(app, "LimitBlockers", Limits.BlockerCodes);
        AssertMapKeys(app, "LimitBrakes", TokenBrake.Reasons);
        AssertMapKeys(app, "LimitUnits", TokenBrake.Reasons);
        AssertMapKeys(app, "SkipReasons", SkipStatus.Reasons);
        AssertMapKeys(app, "LockHolders", LockHolder.All);
        AssertMapKeys(app, "StatusErrors", StatusError.PollCodes);
        Assert.Contains("  ready: \"Ready\",", app, StringComparison.Ordinal);
        Assert.Contains("  brake: \"Held: \",", app, StringComparison.Ordinal);
        Assert.Contains("brakeRunsPerHour: \"Enter a whole number from 1 to 60.\",", app, StringComparison.Ordinal);
    }

    /// <summary>AC-7: the panel's text goes through <c>textContent</c> (directly or through <c>element</c>) only,
    /// and a project name is capped.</summary>
    [Fact]
    public void AppJs_SetsLimitsTextThroughTextContentOnly()
    {
        string app = RepoFiles.Read("src/PRWatch/wwwroot/app.js");
        int start = app.IndexOf("// --- Limits panel ---", StringComparison.Ordinal);
        int end = app.IndexOf("async function loadStatus(machine)", StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        string panel = app[start..end];

        Assert.Contains("node.textContent = text;", panel, StringComparison.Ordinal);
        Assert.Contains("capped(blocker.project, 64)", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("HTML", panel, StringComparison.Ordinal);
        Assert.DoesNotContain(".innerText", panel, StringComparison.Ordinal);
        Assert.DoesNotContain("append(text", panel, StringComparison.Ordinal);
        Assert.Equal(["node.textContent = text;", "node.textContent = LimitTexts.stale;"],
            new Regex(@"\S+\.textContent = [^;]+;").Matches(panel).Select(match => match.Value));
        // A failed load shows a fixed text in place of a stale headline.
        Assert.Contains("stale: \"Can't load the limits right now.\",", app, StringComparison.Ordinal);
        Assert.Equal(2, new Regex(@"renderLimitsFailed\(machine\);\n\s+return false;").Matches(panel).Count);
    }

    /// <summary>AC-8: the panel wraps (no fixed width over 320 px) in light and dark mode; the docs exist and are
    /// linked from CLAUDE.md.</summary>
    [Fact]
    public void Css_StylesTheLimitsPanel_WithoutAWideFixedWidth_AndTheDocsAreLinked()
    {
        string css = RepoFiles.Read("src/PRWatch/wwwroot/prwatch.css");

        Assert.Contains(".limits {", css, StringComparison.Ordinal);
        Assert.Contains("class=\"limits\" id=\"limits\"", RepoFiles.Read("src/PRWatch/wwwroot/index.html"),
            StringComparison.Ordinal);
        Assert.Contains("overflow-wrap: anywhere;", css, StringComparison.Ordinal);
        foreach (Match rule in new Regex(@"(?<selector>[^{}]*\.limits[^{}]*)\{(?<body>[^}]*)\}").Matches(css))
        {
            foreach (Match width in new Regex(@"(?<!-)\b(?:min-)?width:\s*(?<px>[0-9]+)px").Matches(
                rule.Groups["body"].Value))
            {
                Assert.True(int.Parse(width.Groups["px"].Value, System.Globalization.CultureInfo.InvariantCulture)
                    <= 320, rule.Groups["selector"].Value);
            }
        }

        Assert.Contains("prefers-color-scheme: dark", css, StringComparison.Ordinal);
        Assert.Contains("var(--pr-warn-bg)", css, StringComparison.Ordinal);
        string docs = RepoFiles.Read("docs/limits.md");
        Assert.Contains("/api/limits", docs, StringComparison.Ordinal);
        string claudeMd = RepoFiles.Read("CLAUDE.md");
        Assert.Contains("## Docs", claudeMd, StringComparison.Ordinal);
        Assert.Contains("(docs/limits.md)", claudeMd[claudeMd.IndexOf("## Docs", StringComparison.Ordinal)..],
            StringComparison.Ordinal);
    }

    private static LedgerEntry Ended(DateTimeOffset at, double cost)
    {
        return new LedgerEntry { StartedAt = at.AddMinutes(-10), EndedAt = at, CostUsd = cost };
    }

    /// <summary>Every code has a key in the JS map <paramref name="name"/>.</summary>
    private static void AssertMapKeys(string app, string name, IEnumerable<string> codes)
    {
        Match map = new Regex("const " + name + @" = \{(?<body>[^}]*)\};").Match(app);
        Assert.True(map.Success, name);
        foreach (string code in codes)
        {
            Assert.Matches(new Regex(@"(?m)^\s+" + Regex.Escape(code) + @": """), map.Groups["body"].Value);
        }
    }

    [GeneratedRegex("<script[^>]*>[^<]*</script>")]
    private static partial Regex ScriptTag();

    [GeneratedRegex(@"<script(?![^>]*\bsrc=)[^>]*>|<script[^>]*>[^<\s]+</script>", RegexOptions.IgnoreCase)]
    private static partial Regex InlineScript();

    [GeneratedRegex(@"\sstyle\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex StyleAttribute();

    [GeneratedRegex(@"\son[a-z]+\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex EventAttribute();

    [GeneratedRegex(@"\s(?:src|href|action)=""(?<url>[^""]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex UrlAttribute();

    [GeneratedRegex(@"const Shell = \[(?<body>[^\]]*)\];")]
    private static partial Regex ShellList();

    [GeneratedRegex(@"""(?<value>[^""]*)""")]
    private static partial Regex QuotedString();

    [GeneratedRegex(@"<select id=""field-roots-claude-projects""[^>]*></select>\s*<p class=""field-help"">(?<text>[^<]*)</p>")]
    private static partial Regex ProjectsHelp();
}
