# 067 Watch factory pull requests into develop

As the user, I want PRWatch to review factory pull requests into develop, so that factory jobs with merge setting pr go through PRWatch like every other pull request.

Category: feature

## What

PRWatch accepts develop as a base for the factory repository as well as main (PrRules.IsBase and the Roots table in CLAUDE.md). A factory PR into develop is a normal round, not a release; only a PR from develop into main is a release. Every other base stays refused. Tests for each base.

## Why

job.py now takes factory pull requests into develop, but PRWatch refuses them because its rule says factory PRs target main. Without this, factory job pull requests are never reviewed or merged from PRWatch.

## Notes

Proposed by job 560-release-pr-merge-tap.49457f381673433a8c671987ede508c4 (left out of its spec).
