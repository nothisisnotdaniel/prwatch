using System.Diagnostics;
using Microsoft.Extensions.Configuration;

namespace PRWatch.Tests;

/// <summary>How the page server starts the worker (<see cref="WorkerProcess.StartInfo"/>): the whole command line and
/// environment.</summary>
public sealed class WorkerProcessTests
{
    private const string Folder = "/install/server";

    private static readonly Dictionary<string, string> OwnEnvironment = new(StringComparer.Ordinal)
    {
        ["HOME"] = "/Users/me",
        ["USER"] = "me",
        ["TMPDIR"] = "/tmp/me",
        ["PATH"] = "/evil",
        ["PRWATCH_TOKEN"] = "secret",
        ["ANTHROPIC_API_KEY"] = "secret",
    };

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void EveryValue_IsHandedOn_InOneFixedOrder()
    {
        ProcessStartInfo start = Info(
            Folder + "/PRWatch",
            new DevOptions { Port = 18101, ToolPath = "/tools" },
            ("RunTimeoutSeconds", "20"), ("PollTimeoutSeconds", "10"), ("FactoryRoot", "/root dir"),
            ("TokenFile", "/data/access-token"), ("Other", "x"), ("TailnetPort", "8443"),
            ("TailnetHost", "mac.example.ts.net"));

        Assert.Equal(Folder + "/PRWatch.Worker", start.FileName);
        Assert.Equal(
            ["--TokenFile=/data/access-token", "--FactoryRoot=/root dir", "--PollTimeoutSeconds=10",
                "--RunTimeoutSeconds=20", "--TailnetHost=mac.example.ts.net", "--TailnetPort=8443", "--Port=18101",
                "--ToolPath=/tools"],
            start.ArgumentList);
        Assert.Equal("", start.Arguments);
        Assert.False(start.UseShellExecute);
        Assert.True(start.RedirectStandardInput);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void AValueThePageServerWasNotGiven_IsNotHandedOn()
    {
        Assert.Empty(Info(Folder + "/PRWatch", DevOptions.None).ArgumentList);
        Assert.Equal(["--FactoryRoot=/r"],
            Info(Folder + "/PRWatch", DevOptions.None, ("FactoryRoot", "/r"), ("TokenFile", ""), ("TailnetHost", ""))
                .ArgumentList);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void UnderDotnet_TheWorkersDllIsRunByTheSameDotnet()
    {
        ProcessStartInfo start = Info("/usr/local/share/dotnet/dotnet", DevOptions.None, ("FactoryRoot", "/r"));

        Assert.Equal("/usr/local/share/dotnet/dotnet", start.FileName);
        Assert.Equal([Folder + "/PRWatch.Worker.dll", "--FactoryRoot=/r"], start.ArgumentList);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void Environment_IsTheFourValuesAlone()
    {
        ProcessStartInfo start = Info(Folder + "/PRWatch", DevOptions.None);

        Assert.Equal(
            ["HOME=/Users/me", "PATH=" + ChildEnvironment.FixedPath, "TMPDIR=/tmp/me", "USER=me"],
            start.Environment.Select(item => item.Key + "=" + item.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AMissingProgram_IsNoWorker()
    {
        Assert.Null(WorkerProcess.Start(new ProcessStartInfo(
            Path.Combine(Path.GetTempPath(), "prwatch-missing-" + Guid.NewGuid().ToString("N")))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
        }));
    }

    private static ProcessStartInfo Info(string ownProgram, DevOptions dev, params (string Name, string Value)[] values)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(item => item.Name, string? (item) => item.Value))
            .Build();
        return WorkerProcess.StartInfo(ownProgram, Folder, configuration, dev,
            name => OwnEnvironment.GetValueOrDefault(name));
    }
}
