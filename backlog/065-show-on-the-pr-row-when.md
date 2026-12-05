# 065 Show on the PR row when the brake holds a Merge or Cancel tap

As the user, I want a PR row to say when the brake is holding my Merge or Cancel tap, so that I know the tap was taken and when it will run.

Category: ux

## What

While the brake holds (status.brake.holding) and a PR has a recorded request (merge or cancel) that has not run yet, its row shows that the tap waits for the brake and until when, for example "Merge waits for the brake until 11:35" (local time from brake.until). When the brake lifts and the run starts, the hint goes away.

## Why

In the end-to-end test of 2026-12-05 the Merge tap on Times#3 waited about 40 minutes behind the runs-per-hour brake, and the row looked as if nothing had happened. Without a hint the user taps again or thinks PRWatch is broken.

## Notes

Found in the #11 end-to-end test. Watcher.Choose returns null while the brake holds, so taps wait too.
