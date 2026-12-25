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
    public void HostBuild_StalledInTheWait_DisposeReleasesWaitsAndEndsCleanly()
    {
        for (int round = 0; round < 20; round++)
        {
            using ManualResetEventSlim beforeStall = new(initialState: false);
            PrWatchFactory factory = new()
            {
                HostBuildTimeout = TimeSpan.FromSeconds(2),
                StallHostBuild = true,
                BeforeStall = beforeStall.Set,
            };
            Assert.Throws<TimeoutException>(() => factory.CreateClient());
            Assert.True(beforeStall.Wait(TimeSpan.FromSeconds(30)), $"round {round}: BeforeStall was never entered");
            Assert.True(
                ((IAsyncResult)factory.StallEntered).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(30)),
                $"round {round}: the build thread never entered the stall");

            Exception? failure = Record.Exception(factory.Dispose);

            Assert.Null(failure);
            Assert.True(
                factory.StallEnded.IsCompleted, $"round {round}: the stall had not ended when Dispose returned");
            Assert.False(factory.StallEnded.IsFaulted, $"round {round}: {factory.StallEnded.Exception}");
            Assert.False(Directory.Exists(factory.TempFolder));
        }
    }

    [Fact]
    public void HostBuild_DisposedBeforeTheStall_SkipsTheWaitWithoutObjectDisposedException()
    {
        using ManualResetEventSlim entered = new(initialState: false);
        using ManualResetEventSlim go = new(initialState: false);
        PrWatchFactory factory = new()
        {
            HostBuildTimeout = TimeSpan.FromSeconds(2),
            StallHostBuild = true,
            BeforeStall = () =>
            {
                entered.Set();
                go.Wait(TimeSpan.FromSeconds(60));
            },
        };
        try
        {
            Assert.Throws<TimeoutException>(() => factory.CreateClient());
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)), "BeforeStall was never entered");

            factory.Dispose();
        }
        finally
        {
            go.Set();
        }

        Assert.True(
            ((IAsyncResult)factory.StallEnded).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(30)),
            "the stall did not end within 30 s");
        Assert.Null(factory.StallEnded.Exception);
        Assert.True(factory.StallEnded.IsCompletedSuccessfully);
    }

    [Fact]
    public void HostBuild_StalledAndNeverDisposed_EndsTheStallSoonAfterTheTimeout()
    {
        PrWatchFactory factory = new() { HostBuildTimeout = TimeSpan.FromSeconds(2), StallHostBuild = true };
        try
        {
            Assert.Throws<TimeoutException>(() => factory.CreateClient());
            Assert.False(factory.StallEnded.IsCompleted, "the stall ended before the timeout was thrown");
            Stopwatch watch = Stopwatch.StartNew();

            bool ended = ((IAsyncResult)factory.StallEnded).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(60));

            watch.Stop();
            Assert.True(ended, "the stall did not end within 60 s");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"the stall ended after {watch.Elapsed}");
            Assert.True(factory.StallEnded.IsCompletedSuccessfully, $"{factory.StallEnded.Exception}");
        }
        finally
        {
            factory.Dispose();
        }
    }

    [Fact]
    public void DefaultBound_IsWellUnderFiveMinutes()
    {
        using PrWatchFactory factory = new();

        Assert.Equal(PrWatchFactory.DefaultHostBuildTimeout, factory.HostBuildTimeout);
        Assert.True(factory.HostBuildTimeout <= TimeSpan.FromMinutes(1));
    }
}
