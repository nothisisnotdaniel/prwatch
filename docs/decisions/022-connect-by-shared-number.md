# 022 Page and worker connect by a shared number, not by version

Status: accepted
From: PRWatch #115, 2026-12-31

## Context

The page server and the worker compared their versions as exact strings and refused the connection when they differed. Once the page runs on hearth and the worker on the Mac, each updates at its own time, so every release would cut them apart.

## Decision

Page server and worker each carry a separate number that only goes up when the way they talk to each other changes: when the messages change, and also when one side starts to require the other to sign, check or refuse something new, so an older, weaker side can't stay connected. They connect when the numbers are the same, whatever their versions are. When the numbers differ, they don't connect: the page says which side to update, and review, consent and merge taps wait up to 24 hours (record 010).
