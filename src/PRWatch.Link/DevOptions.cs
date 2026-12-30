using System.Globalization;

namespace PRWatch;

/// <summary>The two development values of both programs, <c>--Port</c> and <c>--ToolPath</c>. Only a build with the
/// version <see cref="DevVersion"/> accepts them. They are read from the process's own command line alone, by their
/// exact names, as <c>--Name value</c> or <c>--Name=value</c>: never from the environment, a config file or a
/// request.</summary>
internal sealed record DevOptions
{
    public const string PortName = "--Port";

    public const string ToolPathName = "--ToolPath";

    public const string DevVersion = "dev";

    /// <summary>The port of every build without <see cref="PortName"/>.</summary>
    public const int DefaultPort = 8101;

    /// <summary>The exit code of a program that refuses its command line.</summary>
    public const int RefusedExitCode = 2;

    public const string NotDevText = "--Port and --ToolPath work only in a development build.";

    public const string BadPortText = "--Port must be given once, as a number from 1 to 65535.";

    public const string BadToolPathText = "--ToolPath must be given once, as the absolute path of an existing folder.";

    public static readonly DevOptions None = new();

    /// <summary>The checked port, or <c>null</c> when none was given.</summary>
    public int? Port { get; init; }

    /// <summary>The checked folder where <c>git</c> and <c>gh</c> are looked up first, or <c>null</c>.</summary>
    public string? ToolPath { get; init; }

    /// <summary>The values in <paramref name="args"/> (without the program's own name) for a build of
    /// <paramref name="version"/>, or <c>null</c> with one of the fixed texts in <paramref name="error"/>.</summary>
    public static DevOptions? Read(IReadOnlyList<string> args, string? version, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        List<string?> ports = Values(args, PortName);
        List<string?> folders = Values(args, ToolPathName);
        error = null;
        if (ports.Count + folders.Count == 0)
        {
            return None;
        }

        if (version != DevVersion)
        {
            error = NotDevText;
            return null;
        }

        int port = 0;
        if (ports.Count > 1
            || (ports.Count == 1
                && (!int.TryParse(ports[0], NumberStyles.None, CultureInfo.InvariantCulture, out port)
                    || port is < 1 or > 65535)))
        {
            error = BadPortText;
            return null;
        }

        if (folders.Count > 1 || (folders.Count == 1 && !IsFolder(folders[0])))
        {
            error = BadToolPathText;
            return null;
        }

        return new DevOptions
        {
            Port = ports.Count == 1 ? port : null,
            ToolPath = folders.Count == 1 ? folders[0] : null,
        };
    }

    /// <summary><see cref="Read"/>, but a refusal is written to stderr and ends the process with
    /// <see cref="RefusedExitCode"/>.</summary>
    public static DevOptions ReadOrExit(IReadOnlyList<string> args, string? version)
    {
        DevOptions? options = Read(args, version, out string? error);
        if (options is null)
        {
            Console.Error.WriteLine(error);
            Environment.Exit(RefusedExitCode);
        }

        return options ?? None;
    }

    /// <summary>Every value given for <paramref name="name"/>; <c>null</c> for a name at the end of the line.</summary>
    private static List<string?> Values(IReadOnlyList<string> args, string name)
    {
        List<string?> values = [];
        for (int index = 0; index < args.Count; index++)
        {
            if (args[index] == name)
            {
                values.Add(index + 1 < args.Count ? args[index + 1] : null);
            }
            else if (args[index].StartsWith(name + "=", StringComparison.Ordinal))
            {
                values.Add(args[index][(name.Length + 1)..]);
            }
        }

        return values;
    }

    /// <summary>True for an absolute path of an existing folder that can stand in a <c>PATH</c>-style list.</summary>
    private static bool IsFolder(string? path)
    {
        return path is not null
            && Path.IsPathFullyQualified(path)
            && !HasSeparator(path)
            && !path.Any(char.IsControl)
            && Directory.Exists(path);
    }

    /// <summary>True when the path holds what separates two folders of a <c>PATH</c>: <c>;</c> on Windows, where the
    /// only <c>:</c> is the one after the drive's letter, and <c>:</c> elsewhere.</summary>
    private static bool HasSeparator(string path)
    {
        return OperatingSystem.IsWindows()
            ? path.Contains(';', StringComparison.Ordinal) || path.IndexOf(':', StringComparison.Ordinal) != 1
                || path.IndexOf(':', 2) >= 0
            : path.Contains(':', StringComparison.Ordinal);
    }
}
