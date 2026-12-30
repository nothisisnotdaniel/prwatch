# 018 Every tap on Windows needs Windows Hello

Status: accepted
From: PRWatch #150, 2026-12-30

## Context

On the Mac the page's token is enough for a tap until a device is registered (records 012 to 014). PRWatch gets taps on Windows only now, so no one there relies on the token alone.

## Decision

Every tap on Windows (Review again, Consent, Merge, Cancel) needs a confirmation with Windows Hello, from the first version on. Before Windows Hello is registered on that PC, taps are refused and the page says how to register.
