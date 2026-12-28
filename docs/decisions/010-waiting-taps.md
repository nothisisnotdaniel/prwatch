# 010 Taps wait at most 24 hours and run at most once

Status: accepted
From: PRWatch #122, 2026-12-28

## Context

The page stays open while a worker is away. A tap made then would have to be remembered and made again. The page server that would keep it is not trusted, and today a tap has no id and no time.

## Decision

The page server may keep review, consent and merge taps for a worker that is away, for at most 24 hours, in a private file that survives a restart. The file holds only what the tap needs, no other pull request data. The worker decides whether a tap is still valid and runs each one at most once.
