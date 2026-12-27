# 009 Sign Game Factory requests only for a tap proven to be the user's

Status: accepted
From: PRWatch #125, 2026-12-27

## Context

The Game Factory accepts a merge or a consent only when it is signed with its key, and its contract forbids signing for a caller who isn't authenticated as the user. Since item 113 a tap can also arrive from a page server on another machine, which can't prove yet who tapped.

## Decision

The worker signs a merge or a consent only at a tap that is proven to be the user's, for the head the user was shown, and never for a retry or an automatic run. A merge or a consent for the Game Factory that arrives through a remote page server is refused with a message while a key exists, until item 114 (Face ID) proves who tapped.
