# 012 Register Face ID devices on each machine

Status: accepted
From: PRWatch #134, 2026-12-28

## Context

Several machines can review and merge for one page, and the page server is not trusted.

## Decision

A device is registered on each machine separately, with a command there that shows a matching code. No machine passes a device on to another one.
