# 055 Say when gh's login failed instead of that the repository can't be reached

As the user, I want a waiting review to tell me when gh's login check failed, so that I know to log in to gh instead of checking the network.

Category: ux

## What

When the repository check before a review passes but `gh api user` exits non-zero, the row shows its own fixed text that the GitHub login check failed. It must not claim the login itself is wrong, because a GitHub API outage fails the same way. A failed `git ls-remote` keeps today's text, a timeout stays a timeout, nothing starts, and a later poll tries again. No output of git or gh is shown, stored or logged.

## Why

Both failures show that the repository can't be reached, so the user can't tell a login problem from a network or repository one.

## Notes

Left by review-ux of job 497-review-while-locked (#53).
