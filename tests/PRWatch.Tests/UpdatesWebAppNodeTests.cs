using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PRWatch.Tests;

/// <summary>The folder-not-private text (job 1048, AC-1 to AC-4) and the texts about the review worker (job 1055,
/// AC-10) as the page renders them: the declarations are cut from <c>app.js</c> as served and run in a <c>node</c>
/// subprocess. <c>node</c> must be on <c>PATH</c>.</summary>
public sealed partial class UpdatesWebAppTests
{
    private static readonly TimeSpan NodeTimeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task FolderNotPrivateText_RunInNode_HasTheCommandOnlyForAPlainPath()
    {
        string app = await Fetch("/app.js");
        string[] folders = ["/Users/me/PR\u202EWatch", "/Users/me/PR\u200BWatch", "/Users/me/PRWatch"];
        StringBuilder script = new();
        foreach (string signature in new[]
        {
            "const UpdateTexts =", "function updateFolder(value)", "function shellQuote(value)",
            "function updateResultText(data)",
        })
        {
            script.Append(signature).Append(" {").Append(WebAppTests.Body(app, signature)).Append("\n}\n");
        }

        script.Append("const folders = ").Append(JsonSerializer.Serialize(folders)).Append(";\n");
        script.Append("process.stdout.write(JSON.stringify({ texts: UpdateTexts, results: folders.map("
            + "(folder) => updateResultText({ state: \"folder_not_private\", folder })) }));\n");

        using JsonDocument output = JsonDocument.Parse(await RunNode(script.ToString()));

        JsonElement texts = output.RootElement.GetProperty("texts");
        string unknown = texts.GetProperty("resultFolderNotPrivateUnknown").GetString()!;
        string[] results =
            [.. output.RootElement.GetProperty("results").EnumerateArray().Select(result => result.GetString()!)];
        Assert.Equal(folders.Length, results.Length);
        foreach (string refused in results[..2])
        {
            Assert.Equal(unknown, refused);
            Assert.DoesNotContain("chmod 700 '", refused, StringComparison.Ordinal);
        }

        Assert.Equal(texts.GetProperty("resultFolderNotPrivate").GetString() + "'/Users/me/PRWatch'", results[2]);
        Assert.Contains("chmod 700 '/Users/me/PRWatch'", results[2], StringComparison.Ordinal);
    }

    // --- the review worker isn't running or doesn't answer (job 1055, AC-10) ------------------------

    [Fact]
    public async Task WorkerTexts_AreTheFixedOnes_ForATapAndForASettingsChange()
    {
        string app = await Fetch("/app.js");
        string script = Declarations(app, "const RequestErrors =", "const SettingsErrors =")
            + "process.stdout.write(JSON.stringify([RequestErrors, SettingsErrors].map("
            + "(texts) => [texts.worker_not_running, texts.worker_no_answer])));\n";

        string[][] texts = JsonSerializer.Deserialize<string[][]>(await RunNode(script))!;

        Assert.Equal(
            [
                "Not sent: the review worker isn't running. Try again in a moment.",
                "The review worker didn't answer. Check the pull request before you tap again.",
            ],
            texts[0]);
        Assert.Equal(
            [
                "Not sent: the review worker isn't running. Try again in a moment.",
                "The review worker didn't answer. Check the settings before you save again.",
            ],
            texts[1]);
    }

    /// <summary>Refreshes with the worker, without it, without the server and with the worker again: the main page says
    /// what is wrong, the rows stay as they were, and the good refresh clears the text.</summary>
    [Fact]
    public async Task Refresh_WithoutTheWorker_SaysSo_KeepsTheRows_AndTheNextGoodOneClearsIt()
    {
        JsonElement output = await OnThePage(One + """
            mode = "local";
            fleet[0].prs.push(pull("Times"));
            const refused = [503, "worker_not_running"];
            fleet[0].refuse["GET /api/settings"] = refused;
            """, """
            await loaded();
            const seen = [];
            const good = () => { fleet[0].refuse = {}; };
            const missing = () => { fleet[0].refuse = { "GET /api/settings": refused, "GET /api/prs": refused,
              "GET /api/status": refused, "GET /api/limits": refused }; };
            const settingsLoads = () => calls.filter(call => call.path === "/api/settings").length;
            const before = settingsLoads();
            for (const [next, reachable] of [[missing, true], [good, false], [missing, true], [good, true], [good, true]]) {
              next();
              offline = !reachable;
              await pass(30);
              seen.push({ text: shown($("home-status")), rows: $("prs").querySelectorAll(".pr").length,
                settingsLoads: settingsLoads() - before });
            }
            return seen;
            """);

        const string Missing = "The review worker isn't running. PRWatch is starting it again.";
        JsonElement[] seen = [.. output.EnumerateArray()];
        Assert.Equal([Missing, "Can't reach PRWatch.", Missing, "", ""],
            seen.Select(refresh => refresh.GetProperty("text").GetString()));
        Assert.All(seen, refresh => Assert.Equal(2, refresh.GetProperty("rows").GetInt32()));
        // Settings that failed to load are loaded by the next good refresh, once, not before.
        Assert.Equal([0, 0, 0, 1, 1], seen.Select(refresh => refresh.GetProperty("settingsLoads").GetInt32()));
    }

    /// <summary>Settings that load clear the line a tap without the worker left behind, and no other error line; a load
    /// that fails clears none.</summary>
    [Fact]
    public async Task LoadedSettings_ClearTheMissingWorkerLine_AndNoOtherError()
    {
        JsonElement output = await OnThePage(One + """
            mode = "local";
            const refused = [503, "worker_not_running"];
            fleet[0].refuse["GET /api/settings"] = refused;
            """, """
            await loaded();
            const seen = [];
            const both = () => shown($("settings-error")) + "/" + shown($("switch-error"));
            for (const [error, act] of [
              [refused, () => use($("settings-form"), "submit")],
              [refused, () => flip($("enabled"), false)],
              [[500, "save_failed"], () => flip($("enabled"), false)],
            ]) {
              fleet[0].refuse = { "GET /api/settings": refused, "POST /api/settings": error };
              await act();
              // The settings load only after a load that failed.
              machines[0].settingsFailure = "failed";
              await pass(30);
              const failed = both();
              fleet[0].refuse = {};
              await pass(30);
              seen.push([failed, both()]);
            }
            return seen;
            """);

        string[][] seen = output.Deserialize<string[][]>()!;

        const string Missing = "Not sent: the review worker isn't running. Try again in a moment.";
        const string Other = "/PRWatch could not save the settings. Try again.";
        Assert.Equal([[Missing + "/", "/"], ["/" + Missing, "/"], [Other, Other]], seen);
    }

    // --- a worker on another machine (job 1059) ----------------------------------------------------

    /// <summary>AC-1, AC-4, AC-6, AC-16: what the connection block says for each answer of a page server that names no
    /// list of machines. The stand-in has no way to set HTML, so everything goes through <c>textContent</c>; the block
    /// and its regions are always on the page (job 1090, AC-19).</summary>
    [Fact]
    public async Task Connection_ShowsTheWorker_TheLastState_AndAPairing()
    {
        JsonElement output = await OnThePage("""
            const worker = { remote: true, connected: true, name: "studio", lastConnectedAt: null, hasState: true,
              pairing: null };
            const away = { ...worker, connected: false, lastConnectedAt: "2026-12-27T10:00:00Z" };
            const code = { name: "laptop", code: "12345678", needsConfirm: false };
            const none = { remote: true, connected: false, name: null, lastConnectedAt: null, hasState: false };
            said = { remote: false };
            """, """
            const seen = [];
            for (const body of [
              { remote: false }, worker, away, { ...away, hasState: false }, { ...none, pairing: null },
              { ...none, pairing: code }, { ...worker, pairing: { ...code, needsConfirm: true } },
              { ...none, pairing: { ...code, code: "<b>" } }, { ...worker, name: "<b>", connected: true },
              { ...none, pairing: code }, null,
            ]) {
              said = body;
              offline = body === null;
              await pass(30);
              const line = $("connection-line"), block = $("pairing");
              const time = new Date("2026-12-27T10:00:00Z").toLocaleString([], { dateStyle: "short", timeStyle: "short" });
              seen.push([String($("connection").classList.contains("connection-filled")),
                String(line.classList.contains("warn")), line.textContent.replace(time, "10:00"),
                block.children.slice(0, 2).map(one => one.textContent).join("|"),
                String(block.textContent.includes("Then run the command 'confirm'")),
                String(isShown(line) && isShown(block))]);
            }
            return seen;
            """);

        string[][] seen = output.Deserialize<string[][]>()!;

        const string NoWorker = "No data yet. The page fills in when a worker connects.";
        const string Pairing = "laptop wants to pair|Code: 12345678";
        Assert.Equal(
            [
                ["false", "false", "", "", "false", "true"],
                ["true", "false", "studio is connected.", "", "false", "true"],
                ["true", "true", "studio isn't connected. Last connected 10:00. This is the last known state.", "",
                    "false", "true"],
                ["true", "true", "studio isn't connected. Last connected 10:00. There is no data until it connects.", "",
                    "false", "true"],
                ["true", "true", NoWorker, "", "false", "true"],
                ["true", "true", NoWorker, Pairing, "false", "true"],
                ["true", "false", "studio is connected.", Pairing, "true", "true"],
                ["true", "true", NoWorker, "", "false", "true"],
                ["true", "false", NoWorker, "", "false", "true"],
                ["true", "true", NoWorker, Pairing, "false", "true"],
                // Offline: the line stays, the code goes.
                ["true", "true", NoWorker, "", "false", "true"],
            ],
            seen);
    }

    /// <summary>AC-16: with a worker on another machine the main page doesn't say that PRWatch starts one. The connection
    /// line says that there is no data, so <c>home-status</c> says nothing (job 1090, AC-19).</summary>
    [Fact]
    public async Task Refresh_WithoutData_SaysThatAWorkerHasToConnect()
    {
        JsonElement seen = await OnThePage(One + "fleet[0].connected = false; fleet[0].hasState = false;", """
            await loaded();
            return { line: shown($("connection-line")), status: $("home-status").textContent };
            """);

        Assert.EndsWith("There is no data until it connects.", Text(seen, "line"), StringComparison.Ordinal);
        Assert.Equal("", Text(seen, "status"));
    }

    /// <summary>A tap refused for a worker on another machine doesn't say that the worker isn't running.</summary>
    [Fact]
    public async Task ARefusalForAWorkerOnAnotherMachine_SaysThatItIsNotConnected()
    {
        string app = await Fetch("/app.js");
        string script = "let remoteWorker = false;\n" + Declarations(app, "function refusalText(text)")
            + "const seen = [refusalText(WorkerNotRunning)];\nremoteWorker = true;\n"
            + "seen.push(refusalText(WorkerNotRunning), refusalText(\"other\"));\n"
            + "process.stdout.write(JSON.stringify(seen));\n";

        Assert.Equal(
            [
                "Not sent: the review worker isn't running. Try again in a moment.",
                "Not sent: the review worker isn't connected.",
                "other",
            ],
            JsonSerializer.Deserialize<string[]>(await RunNode(script))!);
    }

    /// <summary>The declarations of <paramref name="app"/> with these signatures, after the one-line texts they
    /// share.</summary>
    private static string Declarations(string app, params string[] signatures)
    {
        StringBuilder script = new();
        foreach (string shared in new[]
        {
            "const WorkerNotRunning = ", "const WorkerAway = ", "const WorkerRequired = ", "const UnknownWorker = ",
            "const AddressCommand = ", "const ConfirmCommand = ", "const RemoveCommand = ",
        })
        {
            script.Append(app.Split('\n').Single(line => line.StartsWith(shared, StringComparison.Ordinal)))
                .Append('\n');
        }

        foreach (string signature in signatures)
        {
            script.Append(signature).Append(" {").Append(WebAppTests.Body(app, signature)).Append("\n}\n");
        }

        return script.ToString();
    }

    [Fact]
    public async Task RunNode_WithoutNodeOnThePath_FailsAndSaysSo()
    {
        DirectoryInfo empty = Directory.CreateTempSubdirectory("prwatch-no-node-");
        try
        {
            InvalidOperationException error =
                await Assert.ThrowsAsync<InvalidOperationException>(() => RunNode("", empty.FullName));

            Assert.Contains("node was not found on PATH", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            empty.Delete(recursive: true);
        }
    }

    /// <summary>Feeds <paramref name="script"/> to <c>node -</c> and returns its standard output. Throws when
    /// <c>node</c> is not in <paramref name="path"/> (default: this process's <c>PATH</c>), exits non-zero or does not
    /// finish in time.</summary>
    private static async Task<string> RunNode(string script, string? path = null)
    {
        string node = TestPrograms.Find("node", path)
            ?? throw new InvalidOperationException("node was not found on PATH. These tests need node installed.");
        DirectoryInfo folder = Directory.CreateTempSubdirectory("prwatch-node-");
        try
        {
            ProcessStartInfo start = new(node)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                WorkingDirectory = folder.FullName,
            };
            start.ArgumentList.Add("-");
            // Removed from the child's environment only, so the caller's settings cannot change the run.
            start.Environment.Remove("NODE_OPTIONS");

            using Process process = Process.Start(start)!;
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            // One bound for feeding the script and for the exit: a node that stops reading cannot hang the test.
            using CancellationTokenSource timeout = new(NodeTimeout);
            try
            {
                try
                {
                    await Task.Run(() =>
                    {
                        process.StandardInput.Write(script);
                        process.StandardInput.Close();
                    }).WaitAsync(timeout.Token);
                }
                catch (IOException)
                {
                    // node ended before it read the script: its exit code and stderr, checked below, say why.
                }

                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new InvalidOperationException("node did not exit within " + NodeTimeout);
            }

            string text = await output;
            string errorText = await error;
            Assert.True(process.ExitCode == 0, "node exited " + process.ExitCode + ":\n" + errorText);
            return text;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
