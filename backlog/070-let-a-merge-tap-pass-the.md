# 070 Let a Merge tap pass the runs-per-hour brake

As the user, I want a Merge I tapped to happen right away, or to be told why it waits, so that I do not think PRWatch is stuck.

Category: ux

## What

A merge request from the user (the Merge tap) currently waits behind the runs-per-hour brake like any review run. Let a user-requested merge of a clean, current round pass the runs-per-hour brake (the budget brakes still apply), or, if it must wait, show in the app that the brake holds it and until when.

## Why

In the #66 hand test (times#5, 2026-12-05) the tap at about 20:02 waited until 20:05:35 because three review runs had used the hourly brake; the app only said "merge requested" and nothing seemed to happen.

## Notes

The brake status is already in status.json (brake.holding, reason, until).
