# 003 Workers are paired by a matching code

Status: accepted
From: PRWatch #113, 2026-12-27

## Context

The page is open to the user's whole Tailscale network without a token, so a stranger's worker must not be able to join or replace one.

## Decision

A worker is paired by a matching code that the user confirms on the worker's machine. The first worker pairs while none is known. Each further one must also be confirmed on a machine that is already paired.
