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
        string app = await Fetch("/app.js");
        string script = """
            const LimitsRoute = "/api/limits", StatusRoute = "/api/status", PrsRoute = "/api/prs";
            const hasToken = () => true, tokenViewShown = () => false;
            const seen = [], shown = {};
            let rows = [], answer = null, settingsLoads = 0;
            const showMessage = (id, text) => { shown[id] = text; };
            const renderLimits = () => {}, renderLimitsFailed = () => {}, renderStatus = () => {};
            const renderPrs = (data) => { rows = data.prs; };
            const loadUpdateResult = async () => {};
            const loadConnection = async () => false;
            const readJson = async (response) => response.body;
            const authFetch = async (route) => answer(route);
            let workerMissing = false, settingsFailure = "";
            const loadSettings = async () => { settingsLoads++; settingsFailure = ""; };

            """.ReplaceLineEndings("\n")
            + Declarations(app, "const Texts =", "async function noteRefusal(response)",
                "async function loadLimits()", "async function loadStatus()", "async function loadPrs()",
                "async function refresh()")
            + """
            const good = () => ({ ok: true, body: { prs: ["one", "two"] } });
            const missing = () => ({ ok: false, body: { error: "worker_not_running" } });
            const offline = () => { throw new Error("offline"); };
            (async () => {
              for (const next of [good, missing, offline, missing, good]) {
                answer = next;
                if (next === missing) {
                  settingsFailure = "failed";
                }
                await refresh();
                seen.push({ text: shown["home-status"], rows: rows.length, settingsLoads });
              }
              process.stdout.write(JSON.stringify({ seen, unreachable: Texts.unreachable }));
            })();

            """.ReplaceLineEndings("\n");

        using JsonDocument output = JsonDocument.Parse(await RunNode(script));

        const string Missing = "The review worker isn't running. PRWatch is starting it again.";
        string unreachable = output.RootElement.GetProperty("unreachable").GetString()!;
        JsonElement[] seen = [.. output.RootElement.GetProperty("seen").EnumerateArray()];
        Assert.Equal(["", Missing, unreachable, Missing, ""],
            seen.Select(refresh => refresh.GetProperty("text").GetString()));
        Assert.All(seen, refresh => Assert.Equal(2, refresh.GetProperty("rows").GetInt32()));
        // Settings that failed to load are loaded by the next good refresh, not before.
        Assert.Equal([0, 0, 0, 0, 1], seen.Select(refresh => refresh.GetProperty("settingsLoads").GetInt32()));
    }

    /// <summary>Settings that load clear the line a tap without the worker left behind, and no other error line; a load
    /// that fails clears none.</summary>
    [Fact]
    public async Task LoadedSettings_ClearTheMissingWorkerLine_AndNoOtherError()
    {
        string app = await Fetch("/app.js");
        string script = """
            const SettingsRoute = "/api/settings", NetworkError = "offline", SettingsErrors = {};
            const shown = {}, seen = [];
            const document = { getElementById: (id) => ({ textContent: shown[id] || "" }) };
            const showMessage = (id, text) => { shown[id] = text; };
            const fillSettings = () => {}, textFor = () => "failed";
            let settingsFailure = "", answer = null;
            const readJson = async (response) => response.body;
            const authFetch = async () => answer;

            """.ReplaceLineEndings("\n")
            + Declarations(app, "async function loadSettings()")
            + """
            (async () => {
              for (const [ok, other] of [[false, WorkerNotRunning], [true, WorkerNotRunning], [true, "other"]]) {
                answer = { ok, body: {} };
                shown["settings-error"] = WorkerNotRunning;
                shown["switch-error"] = other;
                await loadSettings();
                seen.push([shown["settings-error"], shown["switch-error"]]);
              }
              process.stdout.write(JSON.stringify(seen));
            })();

            """.ReplaceLineEndings("\n");

        string[][] seen = JsonSerializer.Deserialize<string[][]>(await RunNode(script))!;

        const string Missing = "Not sent: the review worker isn't running. Try again in a moment.";
        Assert.Equal([[Missing, Missing], ["", ""], ["", "other"]], seen);
    }

    // --- a worker on another machine (job 1059) ----------------------------------------------------

    /// <summary>AC-1, AC-4, AC-6, AC-16: what the connection block says for each answer of the page server. The fake
    /// elements have no way to set HTML, so everything goes through <c>textContent</c>.</summary>
    [Fact]
    public async Task Connection_ShowsTheWorker_TheLastState_AndAPairing()
    {
        string app = await Fetch("/app.js");
        string script = """
            const ConnectionRoute = "/api/connection";
            let remoteWorker = false;
            const nodes = {};
            const node = () => ({ textContent: "", hidden: true, children: [], warn: false,
              classList: { toggle(name, on) { this.owner.warn = on; } },
              replaceChildren(...lines) { this.children = lines; } });
            for (const id of ["connection", "connection-line", "pairing"]) {
              nodes[id] = node();
              nodes[id].classList.owner = nodes[id];
            }
            const document = { getElementById: (id) => nodes[id] };
            const element = (tag, name, text) => text;
            const formatTime = (value) => typeof value === "string" ? "10:00" : "";
            const readJson = async (response) => response.body;
            let answer = null;
            const authFetch = async () => { if (!answer) { throw new Error("offline"); } return answer; };

            """.ReplaceLineEndings("\n")
            + string.Join('\n', app.Split('\n').Where(line =>
                line.StartsWith("const WorkerName = ", StringComparison.Ordinal)
                || line.StartsWith("const PairingCode = ", StringComparison.Ordinal))) + "\n"
            + Declarations(app, "const ConnectionTexts =", "function connectionLine(data)",
                "function renderPairing(pairing)", "async function loadConnection()")
            + """
            const worker = { remote: true, connected: true, name: "studio", lastConnectedAt: null, hasState: true,
              pairing: null };
            const away = { ...worker, connected: false, lastConnectedAt: "2026-12-27T10:00:00Z" };
            const pairing = { name: "laptop", code: "12345678", needsConfirm: false };
            const none = { remote: true, connected: false, name: null, lastConnectedAt: null, hasState: false };
            const answers = [
              { remote: false }, worker, away, { ...away, hasState: false }, { ...none, pairing: null },
              { ...none, pairing }, { ...worker, pairing: { ...pairing, needsConfirm: true } },
              { ...none, pairing: { ...pairing, code: "<b>" } }, { ...worker, name: "<b>", connected: true },
              { ...none, pairing }, null,
            ];
            (async () => {
              const seen = [];
              for (const body of answers) {
                answer = body && { ok: true, body };
                const remote = await loadConnection();
                const line = nodes["connection-line"];
                seen.push([String(remote), String(!nodes.connection.hidden), String(line.warn), line.textContent,
                  String(!nodes.pairing.hidden), nodes.pairing.children.slice(0, 2).join("|"),
                  String(nodes.pairing.children.includes(ConnectionTexts.confirm))]);
              }
              process.stdout.write(JSON.stringify(seen));
            })();

            """.ReplaceLineEndings("\n");

        string[][] seen = JsonSerializer.Deserialize<string[][]>(await RunNode(script))!;

        const string NoWorker = "No data yet. The page fills in when a worker connects.";
        const string Pairing = "laptop wants to pair|Code: 12345678";
        Assert.Equal(
            [
                ["false", "false", "false", "", "false", "", "false"],
                ["true", "true", "false", "studio is connected.", "false", "", "false"],
                ["true", "true", "true",
                    "studio isn't connected. Last connected 10:00. This is the last known state.", "false", "", "false"],
                ["true", "true", "true",
                    "studio isn't connected. Last connected 10:00. There is no data until it connects.", "false", "",
                    "false"],
                ["true", "true", "true", NoWorker, "false", "", "false"],
                ["true", "true", "true", NoWorker, "true", Pairing, "false"],
                ["true", "true", "false", "studio is connected.", "true", Pairing, "true"],
                ["true", "true", "true", NoWorker, "false", "", "false"],
                ["true", "true", "false", NoWorker, "false", "", "false"],
                ["true", "true", "true", NoWorker, "true", Pairing, "false"],
                // Offline: the line stays, the code goes.
                ["false", "true", "true", NoWorker, "false", "", "false"],
            ],
            seen);
    }

    /// <summary>AC-16: with a worker on another machine the main page doesn't say that PRWatch starts one.</summary>
    [Fact]
    public async Task Refresh_WithoutData_SaysThatAWorkerHasToConnect()
    {
        string app = await Fetch("/app.js");
        string script = """
            const shown = {}, showMessage = (id, text) => { shown[id] = text; };
            const hasToken = () => true, tokenViewShown = () => false;
            const missing = async () => { workerMissing = true; return false; };
            const loadLimits = missing, loadStatus = missing, loadPrs = missing;
            const loadConnection = async () => true, loadUpdateResult = async () => {};
            let workerMissing = false, settingsFailure = "";

            """.ReplaceLineEndings("\n")
            + Declarations(app, "const Texts =", "async function refresh()")
            + "refresh().then(() => process.stdout.write(JSON.stringify(shown[\"home-status\"])));\n";

        Assert.Equal("\"No data until a worker connects.\"", await RunNode(script));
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
        foreach (string shared in new[] { "const WorkerNotRunning = ", "const WorkerAway = " })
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
        string node = ProgramPath.Find("node", path ?? Environment.GetEnvironmentVariable("PATH") ?? "")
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
