# 007 A machine tags a pull request before it reviews it

Status: accepted
From: PRWatch #123, 2026-12-27

## Context

Several machines may look after the same project. Without a sign that all of them can see, two would review the same
pull request, comment twice and pay twice.

## Decision

A machine tags a pull request on GitHub before each review or merge (built in #123), and no other machine starts on it
meanwhile. The tag holds for that one run. The machine renews it while it works; after 30 minutes without renewal
another machine may take over.

When two machines tag at nearly the same moment, both wait a moment and read the tags again. The tag that GitHub
recorded first wins, and the other machine takes its own off and waits.

A tag only makes other machines wait. It never counts as a review, a consent or a merge tap.
