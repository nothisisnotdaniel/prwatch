namespace PRWatch.Tests;

/// <summary>The contract's public test key beside a test's own factory root, whole or broken in one way. Never used
/// with a real root.</summary>
internal static class TestKey
{
    /// <summary>The key of the contract's public example.</summary>
    public const string Text = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";

    private const UnixFileMode Mode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const UnixFileMode Mode700 = Mode600 | UnixFileMode.UserExecute;

    public static string Folder(string root)
    {
        return root + "-factory-keys";
    }

    public static string FilePath(string root)
    {
        return Path.Combine(Folder(root), "pr-consent.key");
    }

    /// <summary>Writes <paramref name="content"/> as the key, folder <c>0700</c> and file <c>0600</c>.</summary>
    public static void Write(string root, string content)
    {
        AssertInTemp(root);
        Directory.CreateDirectory(Folder(root));
        SetMode(Folder(root), Mode700);
        File.WriteAllText(FilePath(root), content);
        SetMode(FilePath(root), Mode600);
    }

    /// <summary>Leaves the key as <paramref name="state"/> says: <c>good</c>, <c>no folder</c>, <c>no key</c> or one of
    /// the broken ones.</summary>
    public static void Make(string root, string state)
    {
        AssertInTemp(root);
        string folder = Folder(root);
        string file = FilePath(root);
        string other = root + "-other";
        switch (state)
        {
            case "no folder":
                break;
            case "no key":
                Write(root, Text);
                File.Delete(file);
                break;
            case "good":
                Write(root, Text + "\n");
                break;
            case "short":
                Write(root, Text[1..] + "\n");
                break;
            case "uppercase":
                Write(root, Text.ToUpperInvariant() + "\n");
                break;
            case "extra line":
                Write(root, Text + "\n\n");
                break;
            case "too large":
                Write(root, Text + new string('\n', 5000));
                break;
            case "empty":
                Write(root, "");
                break;
            case "linked key":
                Write(root, Text + "\n");
                File.Move(file, other);
                File.CreateSymbolicLink(file, other);
                break;
            case "dangling key":
                Write(root, Text + "\n");
                File.Delete(file);
                File.CreateSymbolicLink(file, other);
                break;
            case "linked folder":
                Write(root, Text + "\n");
                Directory.Move(folder, other);
                Directory.CreateSymbolicLink(folder, other);
                break;
            case "dangling folder":
                Directory.CreateSymbolicLink(folder, other);
                break;
            case "folder as key":
                Write(root, Text + "\n");
                File.Delete(file);
                Directory.CreateDirectory(file);
                SetMode(file, Mode700);
                break;
            case "file as folder":
                File.WriteAllText(folder, Text + "\n");
                SetMode(folder, Mode600);
                break;
            case "key 0644":
                Write(root, Text + "\n");
                SetMode(file, Mode600 | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                break;
            case "key 0610":
                Write(root, Text + "\n");
                SetMode(file, Mode600 | UnixFileMode.GroupExecute);
                break;
            case "key 0200":
                Write(root, Text + "\n");
                SetMode(file, UnixFileMode.UserWrite);
                break;
            case "folder 0755":
                Write(root, Text + "\n");
                SetMode(folder, Mode700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                break;
            case "folder 0000":
                Write(root, Text + "\n");
                SetMode(folder, UnixFileMode.None);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, "no such key state");
        }
    }

    /// <summary>Gives the key folder its mode back, so the test's folder can be deleted.</summary>
    public static void Unlock(string root)
    {
        if (new DirectoryInfo(Folder(root)) is { Exists: true, LinkTarget: null })
        {
            SetMode(Folder(root), Mode700);
        }
    }

    private static void AssertInTemp(string root)
    {
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(root), StringComparison.Ordinal);
    }

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }
}
