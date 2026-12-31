using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>A worker and a page server over HTTPS (<c>docs/remote-worker.md</c>): the real page server program on a free
/// port of <c>127.0.0.1</c> behind <see cref="TlsFront"/>, and the worker's end in the test process with .NET's own check
/// of the certificate. Everything is in the test's own temp folder; the page server gets none of the environment the tests
/// run in and is killed at the end.</summary>
public sealed class RemoteWorkerHttpsTests : IDisposable
{
    private const string WorkerName = "studio-7f3a";

    private const string Tap = "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":\"" + WatcherRig.ShaA
        + "\",\"consent\":true}";

    /// <summary>The upper bound of every wait: starting a program takes a second or two, reconnecting some
    /// more.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly string folder = RemoteSamples.NewFolder();

    /// <summary>The worker's data folder, which is on the other machine.</summary>
    private readonly string workerFolder = RemoteSamples.NewFolder();

    private readonly PageAddress address = PageAddress.Read("https://" + TlsFront.Host)!;

    private readonly StringBuilder output = new();

    private readonly HttpClient client = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly CancellationTokenSource stop = new();

    private Process? page;

    private string TokenFile => Path.Combine(folder, "data", "PRWatch", DataPaths.TokenFileName);

    private string WorkerTokenFile => Path.Combine(workerFolder, DataPaths.TokenFileName);

    public void Dispose()
    {
        stop.Cancel();
        if (page is not null)
        {
            page.Kill();
            page.WaitForExit();
            page.Dispose();
        }

        client.Dispose();
        stop.Dispose();
        RemoteSamples.Delete(folder);
        RemoteSamples.Delete(workerFolder);
    }

    /// <summary>AC-1, AC-4, AC-5, AC-15.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AWorker_PairsByItsCode_IsShown_AndComesBackAfterABreak()
    {
        int port = await StartPageAsync();
        using TlsFront front = new(port);
        Assert.False((bool)(await View())["hasState"]!);

        // Pair: the terminal and the page show the same name and code, then the user answers.
        TypedReader input = new();
        StringWriter terminal = new();
        RemoteCommands commands = new(input, terminal)
        {
            Open = (page, number, cancellationToken) =>
                RemoteDial.OpenAsync(page, number, front.Client(), cancellationToken),
        };
        Task<int> pairing = commands.RunAsync(
            ["connect", address.Text, "--name", WorkerName, "--TokenFile", WorkerTokenFile], "", stop.Token);
        await WaitFor(async () => (await View())["pairing"] is not null, "the code on the page");
        JsonNode shown = (await View())["pairing"]!;
        string code = (string)shown["code"]!;
        input.Type("y");
        Assert.Equal(0, await pairing.WaitAsync(Bound));
        Assert.Contains("Code: " + code, terminal.ToString(), StringComparison.Ordinal);
        Assert.Equal((WorkerName, false), ((string?)shown["name"], (bool)shown["needsConfirm"]!));
        Assert.Null((await View())["pairing"]);

        // Work.
        MarkedWorker worker = new();
        using PageConnection connection = new(() => worker, WorkerTokenFile, DevOptions.DefaultPort,
            TimeProvider.System, NullLogger.Instance)
        {
            Files = new RemoteFiles(workerFolder),
            Open = (_, _, _, _) => throw new InvalidDataException("dialled this machine"),
            OpenRemote = (page, number, cancellationToken) =>
                RemoteDial.OpenAsync(page, number, front.Client(), cancellationToken),
        };
        await connection.ConnectAsync(stop.Token).WaitAsync(Bound);
        Task serving = connection.ServeAsync(stop.Token);
        await WaitFor(async () => (bool)(await View())["hasState"]!, "the state");
        Assert.Contains(MarkedWorker.Marker, await client.GetStringAsync(PrWatchApp.PrsRoute),
            StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, await Post(PrWatchApp.ReviewRoute, Tap));

        // A break: the last state stays, taps are refused.
        front.Down();
        await WaitFor(async () => !(bool)(await View())["connected"]!, "the break");
        JsonNode away = await View();
        Assert.Equal((WorkerName, true), ((string?)away["name"], (bool)away["hasState"]!));
        Assert.NotNull(away["lastConnectedAt"]);
        Assert.Contains(MarkedWorker.Marker, await client.GetStringAsync(PrWatchApp.PrsRoute),
            StringComparison.Ordinal);
        foreach (string route in new[] { PrWatchApp.ReviewRoute, PrWatchApp.MergeRoute, PrWatchApp.CancelRoute })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, await Post(route, Tap));
        }

        Assert.Equal(HttpStatusCode.ServiceUnavailable, await Post(PrWatchApp.SettingsRoute, "{\"enabled\":true}"));
        Assert.Equal(1, worker.Taps);

        // It comes back by itself.
        front.Up();
        await WaitFor(async () => (bool)(await View())["connected"]!, "the new connection");
        await WaitFor(async () => await Post(PrWatchApp.ReviewRoute, Tap) == HttpStatusCode.Conflict,
            "a tap on the new connection");

        await stop.CancelAsync();
        await serving.WaitAsync(Bound);
        AssertNothingReportedIsOnDisk(code);
    }

    /// <summary>AC-2: over HTTPS, a key the page server doesn't know.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AnUnknownKey_IsRefused()
    {
        using TlsFront front = new(await StartPageAsync());
        using ECDsa key = RemoteKeys.Create();
        using WebSocket socket = await RemoteDial.OpenAsync(
            address, LinkProtocol.Number, front.Client(), stop.Token).WaitAsync(Bound);

        RemoteNews? news = await RemoteDial.ProveAsync(socket, address, key, WorkerName, LinkProtocol.Number,
            RemotePurposes.Work, stop.Token).WaitAsync(Bound);

        Assert.Equal((RemoteStates.Refused, RemoteErrors.UnknownKey), (news?.State, news?.Error));
    }

    /// <summary>Job 1140, AC-11: the page server's number comes from a real 409 over HTTPS.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task APageServerWithALowerNumber_IsNamedAsTooOld()
    {
        using TlsFront front = new(await StartPageAsync());

        OtherNumberException refused = await Assert.ThrowsAsync<OtherNumberException>(() =>
            RemoteDial.OpenAsync(address, LinkProtocol.Number + 1, front.Client(), stop.Token).WaitAsync(Bound));

        Assert.Equal(RemoteCommands.PageOlderText, refused.Text);
        Assert.NotNull((await View())["olderPageAt"]);
    }

    /// <summary>AC-2, AC-7: the worker ends the connection before it has sent a byte of a request.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("unknown authority")]
    [InlineData("expired")]
    [InlineData("other name")]
    public async Task AWrongCertificate_IsRefused_BeforeARequest(string wrong)
    {
        using TlsFront front = new(target: null, wrong == "other name" ? "other.tailnet.ts.net" : TlsFront.Host,
            wrong == "expired");

        await Assert.ThrowsAsync<WebSocketException>(() => RemoteDial.OpenAsync(address, LinkProtocol.Number,
            front.Client(trusted: wrong != "unknown authority"), stop.Token).WaitAsync(Bound));

        await WaitFor(() => Task.FromResult(front.Ended == 1), "the end of the connection");
        Assert.Equal(0, front.Received);
    }

    /// <summary>The positive control of <see cref="AWrongCertificate_IsRefused_BeforeARequest"/>: with the right
    /// certificate the request arrives.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ARightCertificate_LetsTheRequestThrough()
    {
        using TlsFront front = new(target: null);
        Task<WebSocket> opening = RemoteDial.OpenAsync(address, LinkProtocol.Number, front.Client(), stop.Token);

        await WaitFor(() => Task.FromResult(front.Received > 0), "the request");

        front.Down();
        await Assert.ThrowsAsync<WebSocketException>(() => opening.WaitAsync(Bound));
    }

    /// <summary>AC-6.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(PrWatchApp.RemoteWorkersNeedHostText, "--RemoteWorkers", "true")]
    [InlineData(PrWatchApp.BadRemoteWorkersText, "--RemoteWorkers", "maybe", "--TailnetHost", TlsFront.Host)]
    public async Task ABadStart_IsRefusedWithAFixedText(string text, params string[] args)
    {
        Start(FreePort(), args);

        await page!.WaitForExitAsync().WaitAsync(Bound);

        Assert.Equal(DevOptions.RefusedExitCode, page.ExitCode);
        await WaitFor(() => Task.FromResult(Output().Contains(text, StringComparison.Ordinal)), "the text");
    }

    // --- helpers -----------------------------------------------------------------------------------

    /// <summary>Starts the page server and waits until it answers with its token.</summary>
    private async Task<int> StartPageAsync()
    {
        int port = FreePort();
        Start(port, "--RemoteWorkers", "true", "--TailnetHost", TlsFront.Host);
        await WaitFor(() => Task.FromResult(File.Exists(TokenFile) && new FileInfo(TokenFile).Length > 0),
            "the token file");
        client.BaseAddress = new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture));
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", File.ReadAllText(TokenFile).Trim());
        await WaitFor(async () =>
        {
            try
            {
                return await View() is not null;
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
                return false;
            }
        }, "the page server");
        return port;
    }

    private void Start(int port, params string[] args)
    {
        string dotnet = ProgramPath.Find("dotnet", Environment.GetEnvironmentVariable("PATH") ?? "")
            ?? throw new InvalidOperationException("dotnet was not found on PATH.");
        string temp = Path.Combine(folder, "tmp");
        Directory.CreateDirectory(temp);
        ProcessStartInfo start = new(dotnet)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = folder,
        };
        string[] all =
        [
            Path.Combine(AppContext.BaseDirectory, "PRWatch.dll"), "--TokenFile=" + TokenFile,
            "--Port=" + port.ToString(CultureInfo.InvariantCulture), .. args,
        ];
        foreach (string argument in all)
        {
            start.ArgumentList.Add(argument);
        }

        // Nothing of the environment the tests run in.
        start.Environment.Clear();
        start.Environment["HOME"] = folder;
        start.Environment["TMPDIR"] = temp;
        start.Environment["PATH"] = "/usr/bin:/bin";
        // .NET's debugger pipes in the temp folder would block AssertNothingReportedIsOnDisk, which reads every file.
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        page = Process.Start(start)!;
        page.OutputDataReceived += (_, line) => Append(line.Data);
        page.ErrorDataReceived += (_, line) => Append(line.Data);
        page.BeginOutputReadLine();
        page.BeginErrorReadLine();
    }

    /// <summary>AC-5: no file under the page server's home, temp and data folders and no line of its output holds anything
    /// a worker reported. The name in <c>workers.json</c> shows that the search finds what is there.</summary>
    private void AssertNothingReportedIsOnDisk(string code)
    {
        List<string> files = [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)];
        Assert.Equal([KnownWorkersFile.FileName], Holding(files, WorkerName).Select(Path.GetFileName));
        foreach (string reported in new[] { MarkedWorker.Marker, "émile", WatcherRig.ShaA, code })
        {
            Assert.Empty(Holding(files, reported));
            Assert.DoesNotContain(reported, Output(), StringComparison.Ordinal);
        }
    }

    private static List<string> Holding(List<string> files, string text)
    {
        return [.. files.Where(file => File.ReadAllBytes(file).AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0)];
    }

    private async Task<JsonNode> View()
    {
        return JsonNode.Parse(await client.GetStringAsync(PrWatchApp.ConnectionRoute))!;
    }

    private async Task<HttpStatusCode> Post(string route, string body)
    {
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(route, content);
        return response.StatusCode;
    }

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private void Append(string? line)
    {
        lock (output)
        {
            output.AppendLine(line);
        }
    }

    private string Output()
    {
        lock (output)
        {
            return output.ToString();
        }
    }

    private async Task WaitFor(Func<Task<bool>> condition, string what)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(watch.Elapsed < Bound, "timed out waiting for " + what + "\n" + Output());
            await Task.Delay(50);
        }
    }

    /// <summary>A terminal at which the test types one line when it is ready.</summary>
    private sealed class TypedReader : TextReader
    {
        private readonly TaskCompletionSource<string> typed = new();

        public void Type(string line)
        {
            typed.SetResult(line);
        }

        public override string? ReadLine()
        {
            return typed.Task.GetAwaiter().GetResult();
        }
    }
}
