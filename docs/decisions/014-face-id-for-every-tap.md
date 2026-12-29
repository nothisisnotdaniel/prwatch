# 014 Confirm every tap with Face ID, on the Mac setup too

Status: accepted
From: PRWatch #140, 2026-12-28

## Context

From #115 on the page will be open to the tailnet without a token, and the user wants one rule for both setups.
PRWatch must stay usable without Tailscale, where passkeys don't work.

## Decision

From item 140 on Merge, Consent, Review again and Cancel need a passkey signature that the worker checks. Review,
Review now and Review again are labels of the same tap, so this holds for all three. Automatic reviews and merges need
no Face ID.

The signature covers the action, the machine, the root, the project, the pull request number, the exact commit and a
one-time challenge from the worker, and is confirmed with Face ID or Touch ID. The worker refuses one that is missing,
wrong, expired (5 minutes) or already used.

In the Mac setup this starts with the first device registered there; until then the token is enough, afterwards it is
not. With a separate page server, taps are refused until a device is registered, and the page says how to register
one.

Known limit: a tampered page could show one pull request and have another one signed.

Once a device was registered on the Mac, the token alone never accepts one of these taps again, also after the last
device is removed or when the list of devices can't be read. Open for item 140: how the user registers a device again
then.
