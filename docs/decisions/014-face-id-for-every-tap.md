# 014 Confirm every tap with Face ID, on the Mac setup too

Status: accepted
From: PRWatch #140, 2026-12-28

## Context

The page will be open to the tailnet without a token, and the user wants one rule for both setups. PRWatch must stay usable without Tailscale, where passkeys don't work.

## Decision

Merge, Consent, Review again and Cancel need a passkey signature that the worker checks. In the Mac setup this starts with the first device registered there; until then the token is enough. With a separate page server, taps are refused until a device is registered, and the page says how to register one. Automatic reviews and merges need no Face ID.
