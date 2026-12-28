# Test host start-up

How `tests/PRWatch.Tests/PrWatchFactory.cs` starts the in-memory host, why, and how to replay the load that used to
stall it (job 893).

## The cause

Under parallel load (several `dotnet test` runs and other factory jobs, load average 10 to 25 on 10 cores) host
tests hung, or failed with `Timed out waiting for the entry point to build the IHost after 00:05:00`. Stacks of a
stalled test host (`dotnet-stack report` and macOS `sample`) showed the entry-point threads inside
`WebApplication.CreateBuilder` → `JsonConfigurationSource.Build` → `PhysicalFileProvider.Watch` →
`FileSystemWatcher.StartRaisingEvents` → `FSEventStreamStart` → `f2d_register_rpc` (a Mach call to `fseventsd`),
and the disposing hosts inside `PhysicalFilesWatcher.Dispose` → `FileSystemWatcher.Dispose` →
`FSEventStreamStop`, while `fseventsd` ran at about 85 % CPU. Every host's default configuration
(`appsettings.json` and `appsettings.<env>.json`, optional, `reloadOnChange: true`) starts a `FileSystemWatcher`
on the content root (the shared bin folder), so each test host opens and closes an FSEvents stream. When
`fseventsd` is busy, the registration call waits with no timeout and every later start and stop queues behind it.

The cause is outside PRWatch code (macOS `fseventsd`, .NET's `FileSystemWatcher` and the hosting defaults), and
production behaviour is unchanged: the app starts one host for its whole life.

## The fix and the bound

- `PrWatchFactory` passes `hostBuilder:reloadConfigOnChange=false` (`ReloadConfigOnChangeKey`) to every test host,
  so no test host starts a configuration file watcher or an FSEvents stream. PRWatch has no `appsettings` file, so
  nothing a test reads changes.
- `PrWatchFactory.CreateHost` builds and starts the host on its own thread and waits at most `HostBuildTimeout`
  (default 60 s, `DefaultHostBuildTimeout`). Past that the test fails with the fixed
  `HostBuildTimedOutText` ("PrWatchFactory: the in-memory PRWatch host build did not finish within
  HostBuildTimeout ..."), never passes. A build error is rethrown as it is.
- `StallHostBuild` (test-only) blocks the build inside `Build()` until the factory is disposed; dispose releases
  it and disposes a host that finished late. `HostStartTests` covers both.
- The stall ends safely (job 953). The build thread enters and leaves the wait under a lock. `Dispose` first
  closes the stall, so a thread that has not reached it yet skips the wait and stops that build (its factory is
  gone, so nothing would dispose the host). Then it releases the event, waits at most `HostBuildTimeout` for the
  thread to leave the wait, and only then disposes the event. A thread still in the wait after that keeps the
  event undisposed, so no thread ever waits on a disposed event (`ObjectDisposedException`).
- A factory that is never disposed ends its stall on its own 5 s (`StallGrace`) after `CreateHost` has thrown its
  timeout, never earlier. The 2 min `StallLimit` stays only as a backstop.
- Test-only hooks: `BeforeStall` runs on the build thread just before the stall, and `StallEnded` completes when
  the thread has left or skipped the stall, faulted with any exception thrown there.
  `StallEntered` completes once the build thread is inside the stall, so a test can wait for it before `Dispose`.

## Load replay

From the PRWatch folder, with nothing else of this project testing (`job.py testprocs --project PRWatch`):

```sh
export NUGET_PACKAGES=~/.nuget/packages
dotnet build
S=<scratch folder outside the repo>
for i in 1 2 3 4 5 6 7 8 9 10; do
  dotnet test --no-build --blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none \
    --results-directory "$S/tr-$i" > "$S/load-$i.log" 2>&1 &
done
wait
grep -l "Timed out waiting for the entry point" "$S"/load-*.log
```

Each log should end with a passed summary and no file should be listed. Delete the `tr-*` folders afterwards.
