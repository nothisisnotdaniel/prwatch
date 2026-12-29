# 008 Each machine keeps its own settings, off switch and limits

Status: accepted
From: PRWatch #123, 2026-12-27

## Context

Every worker stores its own settings and knows only its own runs. Shared ones would depend on the connection and on
the page server, which is not trusted.

## Decision

Settings, off switch and limits belong to each machine and are shown per machine. The page adds one switch that turns
all connected machines off. Together the machines can spend more than one machine's limit.

There is no switch that turns all machines on. A page server on another machine can only switch a machine off, never
on again, until settings changes are confirmed with Face ID ([record 011](011-paths-only-on-the-mac.md)).
