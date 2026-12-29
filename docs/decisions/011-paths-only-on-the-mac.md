# 011 Paths change only on the worker's machine

Status: accepted
From: PRWatch #114, 2026-12-28

## Context

A settings change can point the Claude program at any executable on the worker's machine, or a root at another
folder's `job.py`. The page server is not trusted, and settings changes are not signed before item 135.

## Decision

Since item 114 folder paths and the Claude program change only with a command on the worker's machine, also when the
page runs on the same machine. The worker itself refuses a settings change that names one; the page only shows them.

Until settings changes are confirmed with Face ID (item 135), a page server on another machine may only switch PRWatch
off; the worker refuses every other settings change from it.
