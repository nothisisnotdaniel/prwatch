# 072 Require passed tests before offering Merge

As the owner, I want the Merge tap only on a round whose tests passed, so that I never merge from the phone before the tests verdict is known.

Category: security
Severity: low

## What

PrActions.For offers merge for a current clean or nit-only round only when its tests verdict is pass (Tests == "pass"). A round with no tests verdict yet (for example an untrusted author before Consent) or failed tests gets no Merge. Applies to clean and nit-only rounds alike.

## Why

Today a current round with Tests null gets the Merge tap (test row nits-no-tests -> consent,merge), so the tap shows before the tests result is known; job.py pr merge still decides, but the tap should not invite a merge that early.

## Notes

Proposed by job 572 (review-security round 1, nit, severity low). Changes the existing rule for clean rounds too.
