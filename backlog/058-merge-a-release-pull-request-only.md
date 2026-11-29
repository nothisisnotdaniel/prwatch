# 058 Merge a release pull request only on a tap

As the user, I want PRWatch to review release pull requests and wait for my Merge tap, so that a release never goes out on its own.

Category: feature

## What

A pull request from develop into main is reviewed like the others and listed as `release`. Merge is offered once the review is clean, and is tied to the head commit that was shown. The auto-merge setting never applies to it, also after a restart, and a push after the tap asks again. The program and file rules in CLAUDE.md stay as they are; if the merge needs more, stop and ask the user. Tests for each of these.

## Why

Every pull request goes through PRWatch, releases included, and the user wants the last word on a release.

## Notes

One identical workflow for both factories and every project, planned on 2026-11-29 for the week of 1 December.
