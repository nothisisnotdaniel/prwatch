# 026 Run every test on Linux

Status: accepted
From: PRWatch #164, 2026-12-31

## Context

The page server is to run on Linux on hearth, while reviews, merges and the install stay on the Mac. The tests had never run on Linux.

## Decision

All tests must pass on Linux too, those of the Mac side included, on every pull request and before every release. A failure stops the release, for the Mac too. Only tests that are Mac only or Windows only are skipped there, each with its named reason. This doesn't offer reviews or the install on Linux.
