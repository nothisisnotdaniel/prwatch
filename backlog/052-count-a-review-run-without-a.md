# 052 Count a review run without a finished round as failed and allow Review again

As the user, I want a review run that produced no finished review to count as failed, so that a pull request is not skipped silently forever.

Category: bug

## What

After a run ends, check the round of the head the run was started for. A run that was asked for a review and leaves no finished round for that head is not ok, even with exit code 0: record a distinct result for it and show on the PR row that the review failed. Keep a short, bounded and safe reason from the run (its final message) so the cause can be read later; show it as plain text, because it can hold untrusted text, and never store secrets. Runs that stop on purpose (waiting for consent or a merge request, jobs running, cancel, stale or invalid request) are no failures. Retry a failed run once on its own for the same head, still under the quiet time, the active-job check and the token brake, then stop. Offer a Review again tap for a trusted PR whose head has no finished round, including one whose run timed out and left the PR in stage review. Skip a PR whose base branch `job.py pr fetch` would refuse (poll reports `base`) without starting claude, and show why.

## Why

On 2026-11-29 the runs for Context #7 and #8 ended after 10 seconds with exit 0 and no round. PRWatch recorded ok, then skipped both heads on every poll, with no error and no button, and the error text was lost. factory #5 timed out on 2026-11-26 and is stuck in stage review with only Cancel. Each such run cost about $0.22.

## Notes

Evidence: during the Context #7 run FETCH_HEAD was written empty and the head commit is missing locally, so `git fetch` over SSH probably failed; the cause is not proven (a keychain lookup was the last logged ssh step). Context #8 targets editor-file-safety, which `pr fetch` refuses. Code: Watcher.Choose skips a head with any run; PrActions.For offers only consent, merge and cancel. The run uses --no-session-persistence, so no transcript is left.
