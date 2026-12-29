# 003 Workers are paired by a matching code

Status: accepted
From: PRWatch #113, 2026-12-27

## Context

From #115 on the page will be open to the user's whole Tailscale network without a token; until then every `/api/`
path needs it. A stranger's worker must not be able to join or replace one.

## Decision

A worker is paired by a matching code that the user confirms on the worker's machine. The first worker pairs while
none is known. Each further one must also be confirmed on a machine that is already paired.

Item 131 adds removing a worker. After the last one is removed none is known, so the next one pairs like the first. A
worker list that can't be read is not an empty one: everything is refused.

Known limit: while no worker is known, any machine that reaches the page server can start the first pairing. So pair
the first worker right after the setup, and confirm only when the name and the code are the same on both ends.
