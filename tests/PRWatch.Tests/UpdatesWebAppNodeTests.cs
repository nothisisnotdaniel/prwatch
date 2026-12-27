using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PRWatch.Tests;

/// <summary>The folder-not-private text as the page renders it (job 1048, AC-1 to AC-4): the declarations are cut from
/// <c>app.js</c> as served and run in a <c>node</c> subprocess. <c>node</c> must be on <c>PATH</c>.</summary>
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
