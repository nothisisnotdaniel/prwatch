# 009 Sign Game Factory requests only for a tap proven to be the user's

Status: accepted
From: PRWatch #125, 2026-12-27

## Context

The Game Factory accepts a merge or a consent only when it is signed with its key, and its contract forbids signing
for a caller who isn't authenticated as the user. Since item 113 a tap can also arrive from a page server on another
machine, which can't prove yet who tapped.

## Decision

The worker signs a merge or a consent only at a tap that is proven to be the user's, for the head the user was shown,
and never for a retry or an automatic run. The key is the Game Factory's signing key on the worker's machine,
`<root>-factory-keys/pr-consent.key`.

A merge or a consent for the Game Factory that arrives through a remote page server is refused with a message while
that key exists. A key that is there but can't be read or isn't valid counts as existing. This ends with item 140:
from then on a tap is proven by the Face ID signature of [record 014](014-face-id-for-every-tap.md).

Known limit until item 140: this refusal covers only the Game Factory. The Claude factory takes no signed requests, so
a merge or a consent for a `claude` root that arrives through a remote page server runs unproven, and a consent runs an
untrusted author's tests on the worker's machine. So set no address for real use before item 140.
