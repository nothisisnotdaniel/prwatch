# 005 The page server keeps the reported state in memory only

Status: accepted
From: PRWatch #113, 2026-12-27

## Context

The state holds titles and links of pull requests in private repositories. The page server runs on another machine.

## Decision

The page server never writes the state a worker reports to disk. After a restart it says that it has no data until a
worker is back.
