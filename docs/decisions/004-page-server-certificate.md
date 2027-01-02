# 004 The worker accepts only the set address with a valid certificate

Status: accepted
From: PRWatch #113, 2026-12-27

## Context

The worker must know that it reached the real page server.

## Decision

The worker connects only to the exact address the user set on its machine, over HTTPS with a valid certificate for
that name. The page server has no key of its own for this.
