using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace PRWatch;

/// <summary>Program 6: <c>gh api --include --hostname github.com</c> on fixed paths, in the project's own repo folder, from
/// which <c>gh</c> fills in <c>{owner}/{repo}</c>. The program is the first <c>gh</c> on the search path, with a fixed
/// <see cref="ProcessStartInfo.ArgumentList"/>, no shell, stdin closed and only the environment of
/// <see cref="GitAccess.SetEnvironment"/>. The arguments vary only by the PR number, the page number and the own label's name
/// and description; nothing read from GitHub is ever one. Each call is killed with its process tree at
/// <see cref="Timeout"/>, or past its limit of output. The output is read in memory only, never logged or stored.</summary>
internal sealed class GitHubCalls : IGitHubCalls
{
    public const int MaxAnswerBytes = 1024 * 1024;

    public const int MaxCommentsBytes = 4 * 1024 * 1024;

    public const int MaxPages = 10;

    public const int MaxCommentPages = 100;

    private const int MaxErrorBytes = 64 * 1024;

    private const int NotFound = 404;

    private const string Repository = "repos/{owner}/{repo}/";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly TimeProvider time;

    private readonly string searchPath;

    public GitHubCalls(TimeProvider time, string searchPath = PollRunner.FixedPath)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(searchPath);
        this.time = time;
        this.searchPath = searchPath;
    }

    /// <summary>Test-only: reads the <see cref="PollRunner.PassedVariables"/> from PRWatch's own environment. Always
    /// <see cref="Environment.GetEnvironmentVariable(string)"/> in production; never set from config or a
    /// request.</summary>
    internal Func<string, string?> ReadVariable { get; init; } = Environment.GetEnvironmentVariable;

    public async Task<GitHubLabelAnswer?> ReadLabelAsync(GitHubPlace place, string name,
        CancellationToken cancellationToken)
    {
        Answer? answer = await GetAsync(place, LabelPath(name), MaxAnswerBytes, cancellationToken);
        if (answer is { Status: NotFound })
        {
            return new GitHubLabelAnswer(null);
        }

        return Read(answer, body => new GitHubLabelAnswer(ReadLabel(body)));
    }

    public async Task<GitHubPull?> ReadPullAsync(GitHubPlace place, int number, CancellationToken cancellationToken)
    {
        Answer? answer = await GetAsync(place, Repository + "pulls/" + Number(number), MaxAnswerBytes, cancellationToken);
        return Read(answer, body => new GitHubPull(
            Text(body.GetProperty("html_url")), Text(body.GetProperty("head").GetProperty("sha"))));
    }

    public async Task<GitHubLabels?> ReadLabelsAsync(GitHubPlace place, int number, CancellationToken cancellationToken)
    {
        (List<GitHubLabel> Items, DateTimeOffset Now)? list = await ReadListAsync(
            place, IssuePath(number) + "/labels", 100, MaxPages, MaxAnswerBytes, ReadLabel, cancellationToken);
        return list is { } read ? new GitHubLabels(read.Items, read.Now) : null;
    }

    public async Task<IReadOnlyList<GitHubLabelEvent>?> ReadEventsAsync(GitHubPlace place, int number,
        CancellationToken cancellationToken)
    {
        (List<GitHubLabelEvent> Items, DateTimeOffset Now)? list = await ReadListAsync(
            place, IssuePath(number) + "/events", 100, MaxPages, MaxAnswerBytes, ReadEvent, cancellationToken);
        return list?.Items;
    }

    public async Task<IReadOnlyList<GitHubComment>?> ReadCommentsAsync(GitHubPlace place, int number,
        CancellationToken cancellationToken)
    {
        (List<GitHubComment> Items, DateTimeOffset Now)? list = await ReadListAsync(
            place, IssuePath(number) + "/comments", 10, MaxCommentPages, MaxCommentsBytes, ReadComment,
            cancellationToken);
        return list?.Items;
    }

    public async Task<IReadOnlyList<GitHubPush>?> ReadPushesAsync(GitHubPlace place, CancellationToken cancellationToken)
    {
        Answer? answer = await GetAsync(place, Repository + "activity?per_page=100", MaxAnswerBytes, cancellationToken);
        return Read(answer, body => body.EnumerateArray()
            .Select(item => new GitHubPush(Text(item.GetProperty("after")), Time(item.GetProperty("timestamp"))))
            .ToList());
    }

    public async Task<string?> ReadLoginAsync(GitHubPlace place, CancellationToken cancellationToken)
    {
        Answer? answer = await GetAsync(place, "user", MaxAnswerBytes, cancellationToken);
        return Read(answer, body => Text(body.GetProperty("login")));
    }

    public Task<bool> CreateLabelAsync(GitHubPlace place, string name, string description,
        CancellationToken cancellationToken)
    {
        return WriteAsync(place, "POST", Repository + "labels", ["name=" + name, "description=" + description],
            cancellationToken);
    }

    public Task<bool> DescribeLabelAsync(GitHubPlace place, string name, string description,
        CancellationToken cancellationToken)
    {
        return WriteAsync(place, "PATCH", LabelPath(name), ["description=" + description], cancellationToken);
    }

    public Task<bool> AddLabelAsync(GitHubPlace place, int number, string name, CancellationToken cancellationToken)
    {
        return WriteAsync(place, "POST", IssuePath(number) + "/labels", ["labels[]=" + name], cancellationToken);
    }

    public async Task<bool> RemoveLabelAsync(GitHubPlace place, int number, string name,
        CancellationToken cancellationToken)
    {
        Answer? answer = await CallAsync(place, "DELETE", IssuePath(number) + "/labels/" + Uri.EscapeDataString(name), [],
            MaxAnswerBytes, cancellationToken);
        return answer is { Status: NotFound } or { IsOk: true };
    }

    private static string LabelPath(string name)
    {
        return Repository + "labels/" + Uri.EscapeDataString(name);
    }

    private static string IssuePath(int number)
    {
        return Repository + "issues/" + Number(number);
    }

    private static string Number(int number)
    {
        return PrRules.IsNumber(number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : throw new ArgumentOutOfRangeException(nameof(number));
    }

    private static GitHubLabel ReadLabel(JsonElement item)
    {
        JsonElement description = item.GetProperty("description");
        return new GitHubLabel(
            Text(item.GetProperty("name")), description.ValueKind == JsonValueKind.Null ? "" : Text(description));
    }

    /// <summary><c>null</c> for an event that is about no label.</summary>
    private static GitHubLabelEvent? ReadEvent(JsonElement item)
    {
        string kind = Text(item.GetProperty("event"));
        return kind is not ("labeled" or "unlabeled")
            ? null
            : new GitHubLabelEvent(
                item.GetProperty("id").GetInt64(), kind == "labeled",
                Text(item.GetProperty("label").GetProperty("name")), Time(item.GetProperty("created_at")));
    }

    /// <summary>The login of a deleted account is empty.</summary>
    private static GitHubComment ReadComment(JsonElement item)
    {
        JsonElement user = item.GetProperty("user");
        JsonElement body = item.GetProperty("body");
        return new GitHubComment(
            item.GetProperty("id").GetInt64(),
            user.ValueKind == JsonValueKind.Null ? "" : Text(user.GetProperty("login")),
            Time(item.GetProperty("created_at")),
            body.ValueKind == JsonValueKind.Null ? "" : Text(body));
    }

    private static string Text(JsonElement value)
    {
        return value.GetString() ?? throw new FormatException("no text");
    }

    private static DateTimeOffset Time(JsonElement value)
    {
        return value.GetDateTimeOffset();
    }

    /// <summary>Reads the answer's JSON; <c>null</c> when the call did not succeed or the JSON is not as expected.</summary>
    private static T? Read<T>(Answer? answer, Func<JsonElement, T> read)
        where T : class
    {
        if (answer is not { IsOk: true })
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(answer.Body);
            return read(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException)
        {
            // A fixed answer only: the text is never logged.
            return null;
        }
    }

    /// <summary>Every page of a list, with the time of the first answer; <c>null</c> when a page fails or there are more
    /// than <paramref name="maxPages"/>.</summary>
    private async Task<(List<T> Items, DateTimeOffset Now)?> ReadListAsync<T>(GitHubPlace place, string path, int pageSize,
        int maxPages, int maxBytes, Func<JsonElement, T?> read, CancellationToken cancellationToken)
        where T : class
    {
        List<T> items = [];
        DateTimeOffset? first = null;
        for (int page = 1; page <= maxPages; page++)
        {
            string query = "?per_page=" + pageSize.ToString(CultureInfo.InvariantCulture)
                + "&page=" + page.ToString(CultureInfo.InvariantCulture);
            Answer? answer = await GetAsync(place, path + query, maxBytes, cancellationToken);
            List<T>? found = Read(answer, body => body.EnumerateArray().Select(read).OfType<T>().ToList());
            if (answer is null || found is null)
            {
                return null;
            }

            first ??= answer.Date;
            items.AddRange(found);
            if (!answer.HasNextPage)
            {
                return (items, first.Value);
            }
        }

        return null;
    }

    private Task<Answer?> GetAsync(GitHubPlace place, string path, int maxBytes, CancellationToken cancellationToken)
    {
        return CallAsync(place, "GET", path, [], maxBytes, cancellationToken);
    }

    private async Task<bool> WriteAsync(GitHubPlace place, string method, string path, string[] fields,
        CancellationToken cancellationToken)
    {
        return await CallAsync(place, method, path, fields, MaxAnswerBytes, cancellationToken) is { IsOk: true };
    }

    /// <summary>Runs one call; <c>null</c> when it did not start, was killed, or its output is no answer.</summary>
    private async Task<Answer?> CallAsync(GitHubPlace place, string method, string path, string[] fields, int maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(place);
        cancellationToken.ThrowIfCancellationRequested();
        string? gh = ProgramPath.Find("gh", searchPath);
        IReadOnlyDictionary<string, string>? variables = GitAccess.Variables(searchPath);
        string? folder = RepositoryCheck.RepositoryFolder(place.Root, place.Project);
        if (gh is null || variables is null || folder is null)
        {
            return null;
        }

        ProcessStartInfo start = new(gh)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        string[] arguments =
        [
            "api", "--include", "--hostname", "github.com", "--method", method, path,
            .. fields.SelectMany(field => new[] { "--raw-field", field }),
        ];
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        GitAccess.SetEnvironment(start, ReadVariable, variables);
        return await RunAsync(start, maxBytes, cancellationToken);
    }

    private async Task<Answer?> RunAsync(ProcessStartInfo start, int maxBytes, CancellationToken cancellationToken)
    {
        // The timeout is armed before the start, so it is running by the time the call can do anything.
        using CancellationTokenSource timeout = new(Timeout, time);
        using CancellationTokenSource reads =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using Process process = new() { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                return null;
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }

        using CancellationTokenRegistration killer = reads.Token.Register(() => Kill(process));
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // Already gone.
        }

        Task<byte[]?> output = ReadToEndAsync(process.StandardOutput.BaseStream, process, maxBytes, reads.Token);
        Task<byte[]?> error = ReadToEndAsync(process.StandardError.BaseStream, process, MaxErrorBytes, reads.Token);
        byte[]? answer = await output;
        bool complete = await error is not null && answer is not null;
        await process.WaitForExitAsync(CancellationToken.None);

        // The PID may already belong to another process, so no kill may run from here on.
        killer.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        if (!complete || timeout.IsCancellationRequested || Answer.Parse(answer!) is not { } parsed)
        {
            return null;
        }

        // gh exits 0 exactly for a 2xx answer; a 404 keeps its answer, because it says that the label isn't there.
        return parsed.IsOk == (process.ExitCode == 0) ? parsed : null;
    }

    /// <summary>The whole stream; <c>null</c> when the read is cancelled, the pipe fails, or there is more than
    /// <paramref name="max"/>, which also kills the process.</summary>
    private static async Task<byte[]?> ReadToEndAsync(Stream stream, Process process, int max,
        CancellationToken cancellationToken)
    {
        using MemoryStream read = new();
        byte[] chunk = new byte[16 * 1024];
        try
        {
            int count;
            while ((count = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (read.Length + count > max)
                {
                    Kill(process);
                    return null;
                }

                read.Write(chunk, 0, count);
            }

            return read.ToArray();
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            return null;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
            or NotSupportedException or AggregateException)
        {
            // Already gone (or not all of the tree could be reached).
        }
    }

    /// <summary>What <c>gh api --include</c> prints: the status line, the headers, an empty line and the body.</summary>
    private sealed record Answer(int Status, DateTimeOffset Date, bool HasNextPage, ReadOnlyMemory<byte> Body)
    {
        public bool IsOk => Status is >= 200 and < 300;

        /// <summary><c>null</c> without a status line, a <c>Date</c> or an end of the headers.</summary>
        public static Answer? Parse(byte[] output)
        {
            int position = 0;
            string? line = NextLine(output, ref position);
            string[] first = line?.Split(' ', 3) ?? [];
            if (first.Length < 2
                || !first[0].StartsWith("HTTP/", StringComparison.Ordinal)
                || !int.TryParse(first[1], NumberStyles.None, CultureInfo.InvariantCulture, out int status))
            {
                return null;
            }

            DateTimeOffset? date = null;
            bool more = false;
            while ((line = NextLine(output, ref position)) is { Length: > 0 })
            {
                int colon = line.IndexOf(':', StringComparison.Ordinal);
                string name = colon < 0 ? "" : line[..colon];
                string value = line[(colon + 1)..].Trim();
                if (name.Equals("Date", StringComparison.OrdinalIgnoreCase)
                    && DateTimeOffset.TryParseExact(value, "r", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed))
                {
                    date = parsed;
                }
                else if (name.Equals("Link", StringComparison.OrdinalIgnoreCase))
                {
                    more = value.Contains("rel=\"next\"", StringComparison.Ordinal);
                }
            }

            return line is null || date is null
                ? null
                : new Answer(status, date.Value, more, output.AsMemory(position));
        }

        /// <summary>The next line without its end; <c>null</c> when the output ends before the line does.</summary>
        private static string? NextLine(byte[] output, ref int position)
        {
            int length = output.AsSpan(position).IndexOf((byte)'\n');
            if (length < 0)
            {
                return null;
            }

            string line = System.Text.Encoding.Latin1.GetString(output, position, length);
            position += length + 1;
            return line.TrimEnd('\r');
        }
    }
}
