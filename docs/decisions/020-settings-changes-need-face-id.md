# 020 Settings changes need Face ID, switching off included

Status: accepted
From: PRWatch #135, 2026-12-31

## Context

An unsigned settings change could turn on automatic merging, which makes signed taps pointless. Switching off only makes a machine safer, but the user wants nobody else in the tailnet to be able to stop it either.

## Decision

Once a machine has had its first device registered, every settings change from the page needs a passkey signature that the worker checks, as for a tap (record 014). This includes switching the machine on or off. Until then the token is enough on the Mac setup, and a page server on another machine can only switch the machine off.

The page at 127.0.0.1, where passkeys don't work, can then no longer change settings or switch off. There is no command to switch off without Face ID; in an emergency the user stops the program on the machine. Paths still change only on the machine (record 011). On Windows this comes with Windows Hello (record 018).
