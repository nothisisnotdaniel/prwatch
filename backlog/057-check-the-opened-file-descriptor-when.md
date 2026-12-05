# 057 Check the opened file descriptor when reading files without following links

As the owner of this Mac, I want PRWatch to check the type of the file it has actually opened, so that a file swapped in between the check and the open is never trusted.

Category: security
Severity: low

## What

In `src/PRWatch/FolderHandleWriter.cs`, `ReadNoFollow` checks the type with `fstatat` on the name and then calls `openat`; the opened descriptor is not checked. Call `fstat` on the opened descriptor, require a regular file there, and close it and refuse the read otherwise. Keep `O_NOFOLLOW` and `O_NONBLOCK`. The reader is shared by the update lock and the job `state.json` read, so both need tests, including a file swapped between the check and the open.

## Why

The file can be swapped between the check and the open. `O_NOFOLLOW` and `O_NONBLOCK` limit what that gives, so the severity is low, but since #52 the reader also reads `state.json`. If it is not done, the type check stays one that a process running as the same user can race.

## Notes

Proposed by job 504-failed-review-runs (review-security, rounds 1 and 2). The same point was noted by job 461. The builder left it because it needs a new libc call in a shared reader, so a job of its own.
