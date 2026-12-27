# 007 A machine tags a pull request before it reviews it

Status: accepted
From: PRWatch #123, 2026-12-27

## Context

Several machines may look after the same project. Without a sign that all of them can see, two would review the same pull request, comment twice and pay twice.

## Decision

A machine tags a pull request on GitHub before each review, and no other machine starts on it meanwhile. The tag holds for that one review. The machine renews it while it works; after 30 minutes without renewal another machine may take over.
