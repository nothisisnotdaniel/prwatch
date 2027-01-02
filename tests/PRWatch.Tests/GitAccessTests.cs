using System.Diagnostics;

namespace PRWatch.Tests;

/// <summary>The git variables of job 497, with the real git offline: a temp repo, a temp <c>HOME</c>, no system
/// config and a fake <c>gh</c>. Nothing here reaches the network.</summary>
public sealed class GitAccessTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "prwatch-git-" + Guid.NewGuid().ToString("N"));

    private readonly string repo;

    private readonly string bin;

    private readonly string gh;

    public GitAccessTests()
    {
        repo = Path.Combine(folder, "repo");
        // A space in the path: the helper's quoting has to hold.
        bin = Path.Combine(folder, "gh bin");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(Path.Combine(folder, "home"));
        gh = FakeGit.WriteGh(bin, "#!/bin/sh\necho \"$@\" >> '" + Log("gh") + "'\n"
            + "echo username=gh-user\necho password=gh-answer\n");
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void Variables_AreTheFixedOnes_InOrder_ForTheFirstExecutableGhInAnAbsoluteFolder()
    {
        string later = Path.Combine(folder, "later");
        FakeGit.WriteGh(later);
        string plain = Path.Combine(folder, "plain");
        Directory.CreateDirectory(plain);
        File.WriteAllText(Path.Combine(plain, "gh"), "");

        IReadOnlyDictionary<string, string>? variables =
            GitAccess.Variables("relative:" + plain + ":" + bin + ":" + later);

        Assert.NotNull(variables);
        Assert.Equal(FakeGit.ExpectedVariables(gh).OrderBy(item => item.Key, StringComparer.Ordinal),
            variables.OrderBy(item => item.Key, StringComparer.Ordinal));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("none")]
    [InlineData("it's")]
    public void Variables_WithoutGh_OrWithAQuoteInItsPath_AreNull(string name)
    {
        string path = Path.Combine(folder, name);
        Directory.CreateDirectory(path);
        if (name != "none")
        {
            FakeGit.WriteGh(path);
        }

        Assert.Null(GitAccess.Variables(path));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("git@github.com:o/r.git", "https://github.com/o/r.git")]
    [InlineData("ssh://git@github.com/o/r.git", "https://github.com/o/r.git")]
    [InlineData("https://github.com/o/r.git", "https://github.com/o/r.git")]
    [InlineData("git@example.com:o/r.git", "git@example.com:o/r.git")]
    [InlineData("ssh://git@example.com/o/r.git", "ssh://git@example.com/o/r.git")]
    public async Task RealGit_ResolvesOnlyGitHubsSshUrlsToHttps(string url, string expected)
    {
        await Git("init", "-q");

        (int exit, string output) = await Git("ls-remote", "--get-url", url);

        Assert.Equal(0, exit);
        Assert.Equal(expected, output.Trim());
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("credential.helper")]
    [InlineData("credential.https://github.com.helper")]
    public async Task RealGit_AsksOnlyGhForGitHub_NeverAHelperOfTheRepository(string key)
    {
        await AddOtherHelper(key);

        (int exit, string output) = await Run(["credential", "fill"], stdin: "protocol=https\nhost=github.com\n\n");

        Assert.Equal(0, exit);
        Assert.Contains("username=gh-user\n", output, StringComparison.Ordinal);
        Assert.Contains("password=gh-answer\n", output, StringComparison.Ordinal);
        Assert.Equal("auth git-credential get\n", File.ReadAllText(Log("gh")));
        Assert.False(File.Exists(Log("other")));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("https", "example.com")]
    [InlineData("https", "gist.github.com")]
    [InlineData("https", "github.com.example.com")]
    [InlineData("http", "github.com")]
    public async Task RealGit_NeverAsksGhForAnotherHost(string protocol, string host)
    {
        await AddOtherHelper("credential.helper");

        (int exit, _) = await Run(["credential", "fill"], stdin: "protocol=" + protocol + "\nhost=" + host + "\n\n");

        Assert.NotEqual(0, exit);
        Assert.False(File.Exists(Log("gh")));
        Assert.False(File.Exists(Log("other")));
    }

    private string Log(string name)
    {
        return Path.Combine(folder, name + ".log");
    }

    private async Task AddOtherHelper(string key)
    {
        await Git("init", "-q");
        string other = FakeGit.WriteScript(Path.Combine(folder, "other"), "helper",
            "#!/bin/sh\necho \"$@\" >> '" + Log("other") + "'\necho username=other\necho password=other\n");
        (int exit, _) = await Git("config", "--local", key, other);
        Assert.Equal(0, exit);
    }

    private Task<(int Exit, string Output)> Git(params string[] arguments)
    {
        return Run(arguments, "");
    }

    private async Task<(int Exit, string Output)> Run(string[] arguments, string stdin)
    {
        ProcessStartInfo start = new(ProgramPath.Find("git", PollRunner.FixedPath)
            ?? throw new InvalidOperationException("no git"))
        {
            WorkingDirectory = repo,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        GitAccess.SetEnvironment(start, name => name == "HOME" ? Path.Combine(folder, "home") : null,
            GitAccess.Variables(bin)!);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(stdin);
        process.StandardInput.Close();
        using CancellationTokenSource bound = new(WatcherRig.Bound);
        await process.WaitForExitAsync(bound.Token);
        await error;
        return (process.ExitCode, await output);
    }
}
