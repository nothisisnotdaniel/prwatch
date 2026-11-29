using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PRWatch.Tests;

/// <summary>Writes an executable <c>python3</c> fake <c>git</c> or <c>gh</c>, or a stub <c>gh</c>, in a folder of the
/// test's own. Run, the fake appends its argv, cwd, environment and stdin to <c>&lt;name&gt;-calls.jsonl</c> next to
/// it and exits with the code in <c>&lt;name&gt;-exit-code</c> (0 without it). With <c>&lt;name&gt;-flood</c> it prints
/// junk until it is killed. With <c>&lt;name&gt;-hang</c> it first starts a sleeping child process, writes
/// <c>&lt;name&gt;-started</c> (both pids, atomically) and sleeps (at most 120 s).</summary>
internal static class FakeGit
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // Variables that /usr/bin/python3 on macOS (the Command Line Tools shim) adds itself.
    private static readonly string[] InterpreterVariables =
        ["SDKROOT", "LC_CTYPE", "__CF_USER_TEXT_ENCODING", "CPATH", "LIBRARY_PATH", "MANPATH"];

    /// <summary>Writes the fake as <c>&lt;folder&gt;/&lt;name&gt;</c> and returns its full path.</summary>
    public static string Write(string folder, string name = "git")
    {
        string python = PollRunner.FindPython() ?? throw new InvalidOperationException("no python3");
        return WriteScript(folder, name, $$"""
            #!{{python}}
            import json, os, subprocess, sys, time
            HERE = os.path.dirname(os.path.abspath(__file__))
            def path(name):
                return os.path.join(HERE, os.path.basename(__file__) + "-" + name)
            line = {"argv": sys.argv[1:], "cwd": os.getcwd(), "env": dict(os.environ), "stdin": sys.stdin.read()}
            with open(path("calls.jsonl"), "a", encoding="utf-8") as f:
                f.write(json.dumps(line) + "\n")
            print("MARKER-STDOUT", flush=True)
            print("MARKER-STDERR", file=sys.stderr, flush=True)
            while os.path.exists(path("flood")):
                sys.stdout.buffer.write(b"y" * 65536)
            if os.path.exists(path("hang")):
                code = "import time; time.sleep(120)"
                child = subprocess.Popen([sys.executable, "-c", code])
                with open(path("started.tmp"), "w", encoding="utf-8") as f:
                    f.write("%d %d" % (os.getpid(), child.pid))
                os.replace(path("started.tmp"), path("started"))
                time.sleep(120)
            code = 0
            if os.path.exists(path("exit-code")):
                with open(path("exit-code"), encoding="utf-8") as f:
                    code = int(f.read())
            sys.exit(code)

            """);
    }

    /// <summary>Writes <c>&lt;folder&gt;/gh</c> and returns its full path.</summary>
    public static string WriteGh(string folder, string script = "#!/bin/sh\nexit 99\n")
    {
        return WriteScript(folder, "gh", script);
    }

    /// <summary>Gives the host's real runner a fake <c>gh</c> in <paramref name="folder"/>, so it never depends on an
    /// installed one.</summary>
    public static void UseGh(PrWatchFactory factory, string folder)
    {
        WriteGh(folder);
        factory.TestServices = services => services.AddSingleton<IReviewRunner>(provider => new ClaudeReviewRunner(
            provider.GetRequiredService<SettingsStore>(),
            provider.GetRequiredService<StatusStore>(),
            provider.GetRequiredService<UsageLedger>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<UpdateLock>(),
            ClaudeReviewRunner.TimeoutFrom(provider.GetRequiredService<IConfiguration>()))
        {
            SearchPath = folder,
        });
    }

    public static string WriteScript(string folder, string name, string script)
    {
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, name);
        File.WriteAllText(file, script.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, Private);
        }

        return file;
    }

    /// <summary>The pids of a hanging fake and its child, or <c>null</c> before <c>started</c> exists.</summary>
    public static int[]? Started(string folder, string name = "git")
    {
        string file = Path.Combine(folder, name + "-started");
        return File.Exists(file)
            ? [.. File.ReadAllText(file).Split(' ').Select(pid => int.Parse(pid, CultureInfo.InvariantCulture))]
            : null;
    }

    public static IReadOnlyList<JsonElement> Calls(string folder, string name = "git")
    {
        return FakeJobPy.Calls(Path.Combine(folder, name + "-calls.jsonl"));
    }

    /// <summary>The git variables for the helper <paramref name="gh"/>, written out on their own.</summary>
    public static IReadOnlyDictionary<string, string> ExpectedVariables(string gh)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_CONFIG_COUNT"] = "4",
            ["GIT_CONFIG_KEY_0"] = "url.https://github.com/.insteadOf",
            ["GIT_CONFIG_VALUE_0"] = "git@github.com:",
            ["GIT_CONFIG_KEY_1"] = "url.https://github.com/.insteadOf",
            ["GIT_CONFIG_VALUE_1"] = "ssh://git@github.com/",
            ["GIT_CONFIG_KEY_2"] = "credential.helper",
            ["GIT_CONFIG_VALUE_2"] = "",
            ["GIT_CONFIG_KEY_3"] = "credential.https://github.com.helper",
            ["GIT_CONFIG_VALUE_3"] = "!'" + gh + "' auth git-credential",
        };
    }

    /// <summary>Asserts that <paramref name="env"/> is exactly <paramref name="expected"/>, apart from the python3
    /// shim's own variables.</summary>
    public static void AssertEnvironment(JsonElement env, IReadOnlyDictionary<string, string> expected)
    {
        Assert.Equal(
            expected.Select(item => item.Key + "=" + item.Value).Order(StringComparer.Ordinal),
            env.EnumerateObject()
                .Where(item => expected.ContainsKey(item.Name) || !InterpreterVariables.Contains(item.Name))
                .Select(item => item.Name + "=" + item.Value.GetString())
                .Order(StringComparer.Ordinal));
    }
}
