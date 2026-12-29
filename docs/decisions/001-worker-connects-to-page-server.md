# 001 The worker connects to the page server

Status: accepted
From: PRWatch #117, 2026-12-27

## Context

PRWatch is being split into a page server and a worker. The page server moves to hearth later, while the worker stays
on the Mac, where nothing may listen for hearth.

## Decision

The worker connects to the page server, never the other way round. While both run on the Mac, the link uses the
loopback address (`127.0.0.1`) and PRWatch's existing token.
