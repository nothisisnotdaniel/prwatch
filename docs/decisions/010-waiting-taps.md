# 010 Taps wait at most 24 hours and run at most once

Status: accepted
From: PRWatch #122, 2026-12-28

## Context

The page stays open while a worker is away. A tap made then would have to be remembered and made again. The page
server that would keep it is not trusted, and today a tap has no id and no time.

## Decision

The page server may keep review, consent and merge taps for a worker that is away, for at most 24 hours, in a private
file that survives a restart. The file holds only what the tap needs, no other pull request data. A new commit ends a
waiting tap.

The worker decides whether a tap is still valid and runs each one at most once; it never takes the page server's word
for it. The action and the commit come from the signed tap ([record 014](014-face-id-for-every-tap.md)). Item 122
builds this. Its spec has to settle how the worker proves a tap's age and how it remembers used taps after a restart.

Open for items 122 and 140: how a waiting tap is signed. A worker that is away can't issue the one-time challenge of
record 014, and that signature expires after 5 minutes. Whatever they settle, once a device is registered no waiting
tap runs without a passkey signature that the worker checked.
