using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PRWatch.Tests;

/// <summary>The in-memory host's start-up as <see cref="PrWatchFactory"/> runs it (docs/test-host.md): no
/// configuration file watcher (the FSEvents stream that stalled host builds under load) and a bounded host build
/// that fails with a fixed text instead of hanging.</summary>
public sealed class HostStartTests
{
    [Fact]
    public void TestHost_HasNoReloadingConfigurationFile()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();

        IConfigurationRoot configuration =
            (IConfigurationRoot)factory.Services.GetRequiredService<IConfiguration>();
        FileConfigurationProvider[] files = configuration.Providers.OfType<FileConfigurationProvider>().ToArray();

        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.False(file.Source.ReloadOnChange));
        Assert.Equal("false", configuration[PrWatchFactory.ReloadConfigOnChangeKey]);
    }

    [Fact]
    public void HostBuild_ForcedToStall_FailsWithinTheBound_WithTheFixedText()
    {
        TimeSpan bound = TimeSpan.FromSeconds(2);
        using PrWatchFactory factory = new() { HostBuildTimeout = bound, StallHostBuild = true };
        Stopwatch watch = Stopwatch.StartNew();

        TimeoutException failure = Assert.Throws<TimeoutException>(() => factory.CreateClient());

        watch.Stop();
        Assert.Equal(PrWatchFactory.HostBuildTimedOutText, failure.Message);
        Assert.True(watch.Elapsed >= bound - TimeSpan.FromMilliseconds(100), $"failed after {watch.Elapsed}");
        // Well under HostFactoryResolver's own 5 min and the CI blame-hang timeout, with room for a busy machine.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"failed after {watch.Elapsed}");
    }

    [Fact]
    public void HostBuild_ForcedToStall_IsReleasedOnDispose_AndTheFolderIsRemoved()
    {
        PrWatchFactory factory = new() { HostBuildTimeout = TimeSpan.FromSeconds(2), StallHostBuild = true };
        Assert.Throws<TimeoutException>(() => factory.CreateClient());

        factory.Dispose();

        Assert.False(Directory.Exists(factory.TempFolder));
    }

    [Fact]
    public void DefaultBound_IsWellUnderFiveMinutes()
    {
        using PrWatchFactory factory = new();

        Assert.Equal(PrWatchFactory.DefaultHostBuildTimeout, factory.HostBuildTimeout);
        Assert.True(factory.HostBuildTimeout <= TimeSpan.FromMinutes(1));
    }
}
