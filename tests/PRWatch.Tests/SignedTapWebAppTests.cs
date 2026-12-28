using System.Text.Json;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>The texts of a refused and an expired signed tap (job 1071, AC-12 and AC-16), as <c>app.js</c> gives them in
/// a <c>node</c> subprocess.</summary>
public sealed partial class UpdatesWebAppTests
{
    [Fact]
    public async Task RefusedSignedTap_HasItsOwnFixedText_WithoutAPath()
    {
        string app = await Fetch("/app.js");
        string script = Declarations(app, "const RequestErrors =")
            + "process.stdout.write(JSON.stringify(RequestErrors));\n";

        Dictionary<string, string> texts =
            JsonSerializer.Deserialize<Dictionary<string, string>>(await RunNode(script))!;

        string[] signed =
            [texts[RequestErrors.RemoteTap], texts[RequestErrors.KeyNotPrivate], texts[RequestErrors.KeyInvalid]];
        Assert.Equal(texts.Count, texts.Values.Distinct().Count());
        Assert.All(signed, text => Assert.StartsWith("Not sent: ", text, StringComparison.Ordinal));
        // The only paths are those of the commands to run, never the key's own.
        const string NewKey = "run `python3 factory/tools/job.py pr key` in the Game Factory";
        const string Disconnect = "`./PRWatch.Worker disconnect`";
        Assert.All(signed, text => Assert.DoesNotContain(
            "/", text.Replace(NewKey, "", StringComparison.Ordinal).Replace(Disconnect, "", StringComparison.Ordinal),
            StringComparison.Ordinal));
        Assert.Contains("another machine", signed[0], StringComparison.Ordinal);
        Assert.Contains(Disconnect, signed[0], StringComparison.Ordinal);
        Assert.Contains("mode 600 for the key file and 700 for its folder", signed[1], StringComparison.Ordinal);
        Assert.Contains(NewKey, signed[2], StringComparison.Ordinal);
    }

    /// <summary>AC-16: a failed review says what happens next once the tap has expired, as without a request.</summary>
    [Fact]
    public async Task FailedRun_WithAnExpiredTap_SaysWhatHappensNext()
    {
        string app = await Fetch("/app.js");
        string script = Declarations(app, "function failedNext(pr)")
            + "const Texts = { retries: 'retries', waitsForTap: 'waits' };\n"
            + "process.stdout.write(JSON.stringify([\n"
            + "failedNext({ request: 'merge', requestExpired: 'merge', run: {} }),\n"
            + "failedNext({ request: 'merge', requestExpired: 'merge', run: { willRetry: true } }),\n"
            + "failedNext({ request: 'merge', requestExpired: null, run: {} }),\n"
            + "failedNext({ request: null, requestExpired: null, run: {} })]));\n";

        string[] seen = JsonSerializer.Deserialize<string[]>(await RunNode(script))!;

        Assert.Equal(["waits", "retries", "", "waits"], seen);
    }

    /// <summary>AC-16: the expired line stands in place of the waiting, the brake and the request line, also once the poll
    /// lists no request any more.</summary>
    [Fact]
    public async Task ExpiredTap_ShowsItsLine_InPlaceOfTheOthers()
    {
        string app = await Fetch("/app.js");
        string row = WebAppTests.Body(app, "function prRow(pr)");
        int from = row.IndexOf("if (showsWaiting(pr))", StringComparison.Ordinal);
        int to = row.IndexOf("const actions =", StringComparison.Ordinal);
        string script = Declarations(app, "const ExpiredTaps =", "function textFor(map, code, fallback)")
            + "const Fallback = 'fallback', RequestUnused = 'unused', Requests = {}, Waitings = {}, Texts = {};\n"
            + "const waitingText = pr => pr.waiting;\n"
            + "function showsWaiting(pr) {" + WebAppTests.Body(app, "function showsWaiting(pr)") + "\n}\n"
            + "const element = (tag, name, text) => text, isSent = () => false;\n"
            + "const brakeWaitText = brake => brake ? 'brake' : '';\n"
            + "function lines(pr) { const seen = []; const row = { append: line => seen.push(line) };\n"
            + row[from..to] + "\nreturn seen; }\n"
            + "process.stdout.write(JSON.stringify([\n"
            + "lines({ requestExpired: 'merge', request: 'merge', waiting: 'timeout', brakeWait: {} }),\n"
            + "lines({ requestExpired: 'consent', request: null }),\n"
            + "lines({ requestExpired: null, request: 'merge', brakeWait: {} }),\n"
            + "lines({ requestExpired: null, request: null }),\n"
            + "lines({ waiting: 'reviewed_elsewhere', request: null }),\n"
            + "lines({ waiting: 'reviewed_elsewhere', request: 'review', brakeWait: {} }),\n"
            + "lines({ waiting: 'reviewed_elsewhere', request: 'review', requestUnused: true }),\n"
            + "lines({ waiting: 'tagged', request: 'review', brakeWait: {} })]));\n";

        string[][] seen = JsonSerializer.Deserialize<string[][]>(await RunNode(script))!;

        Assert.Equal(["Your Merge tap expired after 24 hours. Tap again if you still want it."], seen[0]);
        Assert.Equal(["Your Consent tap expired after 24 hours. Tap again if you still want it."], seen[1]);
        Assert.Equal(["brake"], seen[2]);
        Assert.Empty(seen[3]);
        // "Tap Review" goes once that tap is pending; every other reason to wait stays beside a request.
        Assert.Equal(["reviewed_elsewhere"], seen[4]);
        Assert.Equal(["brake"], seen[5]);
        Assert.Equal(["reviewed_elsewhere", "unused"], seen[6]);
        Assert.Equal(["tagged", "brake"], seen[7]);
    }
}
