# 018 Every tap and settings change on Windows needs Windows Hello

Status: accepted
From: PRWatch #150, 2026-12-30

## Context

On the Mac the page's token is enough for a tap until a device is registered (records 012 to 014). Taps on Windows are new with this version, so no one there relies on the token alone.

## Decision

Every tap on Windows (Review again, Consent, Merge, Cancel) needs a confirmation with Windows Hello, from the first version on. Before Windows Hello is registered on that PC, taps are refused and the page says how to register.

Changing settings from the page on Windows needs the same confirmation, because an unconfirmed change could turn on automatic merging and make confirmed merges pointless.
