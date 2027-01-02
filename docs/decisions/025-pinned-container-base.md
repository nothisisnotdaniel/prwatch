# 025 Pin the container's Linux base

Status: accepted
From: PRWatch #160, 2026-12-31

## Context

The container's Linux base with the .NET parts needs security fixes now and then. Taking the newest one at each build would let the same PRWatch version behave differently from one build to the next.

## Decision

The base is fixed to one exact version (its digest) in the repository. Dependabot opens a pull request into develop at most once a month when a newer one exists. An urgent security fix of the base is not left for that: it gets its own pull request by hand right away, reviewed and merged like Dependabot's. Dependabot counts as an author without write access, so the user gives Consent and Merge by tap.
