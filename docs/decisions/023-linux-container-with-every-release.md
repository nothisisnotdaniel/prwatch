# 023 Release the Linux container with every release

Status: accepted
From: PRWatch #160, 2026-12-31

## Context

The page server is to run on hearth, a 64-bit ARM Linux machine, and hearth should never build anything itself. Until now a release held only the Mac build.

## Decision

Every release, pre-releases too, holds a Linux arm64 container of the page server. The release workflow builds it, starts it on an arm64 runner and checks that it answers. If building, starting or checking it fails, nothing is released, for the Mac either, until the fault is fixed.
