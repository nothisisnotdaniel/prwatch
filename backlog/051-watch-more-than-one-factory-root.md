# 051 Watch more than one factory root

As the user, I want PRWatch to watch GameFactory next to the Claude workspace, so that Kessa's pull requests are checked too.

Category: feature

## What

Let the settings hold several factory roots instead of the one `factoryRoot`, and move an existing settings file over without losing anything. Poll each root with its own `job.py pr poll`, and start its review with that root's headless command and root as cwd: `/factory pr --headless` for the Claude workspace, `/game pr --headless` for GameFactory, picked from a fixed list, never from a string in the settings. Key PRs, status, picks and requests by root and project, because both roots have a project `factory`. Validate every root as today. A root that fails to poll is shown as an error and doesn't stop the others. The token brake and the one-review-at-a-time rule stay shared by all roots. Auto-review and auto-merge are set per root, and auto-merge is off for a newly added root. PRs of a project without CI are never merged automatically.

## Why

PRWatch reads one root (/Volumes/External/Claude), and Kessa lives in /Volumes/External/GameFactory. Auto-merge of trusted PRs is on today and must not reach Kessa, which has no CI.

## Notes

Do it after the GameFactory story 'Pull request polling and headless review for games' is done and released to its main; `after` can't name an item in another factory root, so check this by hand. High risk: PRWatch/CLAUDE.md allows starting claude only for `/factory pr` reviews, so that rule has to be extended by the user.
