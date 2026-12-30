namespace PRWatch.Tests;

/// <summary><see cref="DevOptions"/>, the development values <c>--Port</c> and <c>--ToolPath</c>: a <c>dev</c> build
/// takes them, every other build refuses each of them, and nothing but the exact names on the command line counts. Each
/// test has its own temp folder.</summary>
public sealed class DevOptionsTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-dev-").FullName;

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DevBuild_TakesBothValues(bool joined)
    {
        string[] args = joined
            ? ["--Port=18101", "--ToolPath=" + folder]
            : ["--FactoryRoot", "/x", "--Port", "18101", "--ToolPath", folder];

        DevOptions? options = DevOptions.Read(args, "dev", out string? error);

        Assert.Null(error);
        Assert.Equal(new DevOptions { Port = 18101, ToolPath = folder }, options);
    }

    [Theory]
    [InlineData("1.2.3")]
    [InlineData("1.2.3-develop.4")]
    [InlineData("dev2")]
    [InlineData("DEV")]
    [InlineData("")]
    [InlineData(null)]
    public void EveryOtherBuild_RefusesEach_InBothForms(string? version)
    {
        foreach (string[] args in new string[][]
        {
            ["--Port=18101"], ["--Port", "18101"], ["--ToolPath=" + folder], ["--ToolPath", folder],
            ["version", "--Port=18101"], ["--Port"], ["--ToolPath="],
        })
        {
            Assert.Null(DevOptions.Read(args, version, out string? error));
            Assert.Equal(DevOptions.NotDevText, error);
        }

        Assert.Same(DevOptions.None, DevOptions.Read(["--TokenFile=/x"], version, out string? none));
        Assert.Null(none);
    }

    [Theory]
    [InlineData("--Port=0")]
    [InlineData("--Port=65536")]
    [InlineData("--Port=-1")]
    [InlineData("--Port=+80")]
    [InlineData("--Port= 80")]
    [InlineData("--Port=80a")]
    [InlineData("--Port=")]
    [InlineData("--Port")]
    [InlineData("--Port=80", "--Port=81")]
    [InlineData("--Port=80", "--Port", "80")]
    public void BadPort_IsRefused(params string[] args)
    {
        Assert.Null(DevOptions.Read(args, "dev", out string? error));
        Assert.Equal(DevOptions.BadPortText, error);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void BadToolPath_IsRefused()
    {
        string file = Path.Combine(folder, "file");
        File.WriteAllText(file, "");
        string colon = Path.Combine(folder, "a:b");
        Directory.CreateDirectory(colon);
        foreach (string[] args in new string[][]
        {
            ["--ToolPath="], ["--ToolPath"], ["--ToolPath=tools"], ["--ToolPath=" + folder + "/missing"],
            ["--ToolPath=" + file], ["--ToolPath=" + colon], ["--ToolPath=" + folder, "--ToolPath=" + folder],
        })
        {
            Assert.Null(DevOptions.Read(args, "dev", out string? error));
            Assert.Equal(DevOptions.BadToolPathText, error);
        }
    }

    [Theory]
    [InlineData("--port=18101")]
    [InlineData("--PORT", "18101")]
    [InlineData("/Port=18101")]
    [InlineData("Port=18101")]
    [InlineData("--toolpath=/tmp")]
    [InlineData("--Ports=1")]
    public void OnlyTheExactNames_Count(params string[] args)
    {
        Assert.Same(DevOptions.None, DevOptions.Read(args, "dev", out string? error));
        Assert.Null(error);
        Assert.Same(DevOptions.None, DevOptions.Read(args, "1.2.3", out error));
        Assert.Null(error);
    }

    /// <summary>The values come from the arguments alone: neither program's code reads them from its configuration,
    /// which on the page server holds the environment too.</summary>
    [Fact]
    public void NoCode_ReadsThemFromTheConfiguration()
    {
        foreach (string folderName in new[] { "src/PRWatch", "src/PRWatch.Link", "src/PRWatch.Worker" })
        {
            string full = RepoFiles.PathOf(folderName);
            foreach (string file in Directory.EnumerateFiles(full, "*.cs", SearchOption.AllDirectories)
                .Where(file => !Path.GetRelativePath(full, file).StartsWith("obj", StringComparison.Ordinal)))
            {
                string code = File.ReadAllText(file);
                Assert.DoesNotContain("\"Port\"", code, StringComparison.Ordinal);
                Assert.DoesNotContain("\"ToolPath\"", code, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void NoScript_NamesThem()
    {
        string[] scripts = Directory.GetFiles(RepoFiles.PathOf("scripts"), "*", SearchOption.AllDirectories);
        Assert.NotEmpty(scripts);
        foreach (string script in scripts)
        {
            string text = File.ReadAllText(script);
            Assert.DoesNotContain(DevOptions.PortName, text, StringComparison.Ordinal);
            Assert.DoesNotContain(DevOptions.ToolPathName, text, StringComparison.Ordinal);
        }
    }
}
