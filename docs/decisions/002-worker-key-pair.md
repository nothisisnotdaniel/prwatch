# 002 Each worker proves itself with its own key pair

Status: accepted
From: PRWatch #113, 2026-12-27

## Context

The worker connects from its machine to a page server on another machine that is not trusted. A shared secret read there could be used to pose as the worker, and a Tailscale identity covers every program on the machine.

## Decision

Each worker has its own key pair. The private key never leaves the worker's machine and lies in a file only the user can read. The page server holds only public keys.
