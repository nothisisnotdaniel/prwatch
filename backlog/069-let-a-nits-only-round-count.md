# 069 Let a nits-only round count as clean

As the user, I want a review round with only nits (no blocking findings, tests pass, mergeable) to be able to count as clean, so that a trusted PR is offered for merge (or merged on its own) instead of always needing a rework.

Category: feature

## What

Today a round is clean only with no findings at all, so a single nit turns it into a rework offer and hides the Merge tap and trusted auto-merge. Add a setting (default to decide in the spec) so that a round whose only findings are nits counts as clean; the nits stay in the PR comment. Show the setting in the app next to the trusted auto-merge switch.

## Why

Both Times PRs in the #66 hand test (times#4, times#5 on 2026-12-05) passed with no blocking findings but needed a full factory rework because of 1-3 nits each, which costs a builder round, reviews and an approver every time.

## Notes

Auto-merge of trusted authors must still need the existing switch; this only changes what counts as clean. Consider whether nits-only should allow the tap but not auto-merge.
