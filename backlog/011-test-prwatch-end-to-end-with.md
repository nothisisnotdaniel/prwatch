# 011 Test PRWatch end to end with a real PR

Category: ci

## What

With PRWatch installed and switched on, open a small PR from a trusted and an untrusted account, watch the review run, tap Consent and Merge, and check cost, brake and status.

## Why

Only a real run proves the login, the flags and the taps work together.

## Result (2026-12-05, v0.2.0)

- Untrusted (Times#3 by a fork account): Consent tapped three times, three review rounds, round 3 clean, Merge tapped; merged into develop at 10:24:25 UTC (2deec95).
- Trusted (factory#13): two reviews, both CHANGES for real issues; the Cancel tap worked and the PR was closed.
- The runs-per-hour brake tripped as designed. Six runs cost $2.89 in all, each under the $2 cap.
- Gaps: a trusted auto-merge was never seen (it needs factory#128 and #54 first). The brake also held the Merge tap for about 40 minutes, and the row did not say so. A round with only nits offers no Merge (#64).
