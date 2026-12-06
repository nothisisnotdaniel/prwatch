# 074 Pin the /game pr argv and permission lists so game PR reviews can start

As the user, I want PRWatch to start `/game pr --headless` reviews for Kessa PRs in /Volumes/External/GameFactory, so that game PRs get reviewed like the factory ones.

Category: feature

## What

Pin in code the fixed argv and the allowed/denied tool lists for `claude -p` running `/game pr --headless` in the game root (the CLAUDE.md rule already allows it from a fixed list in code). Turn the game row of RootKinds from not-ready into ready: taps then start runs instead of answering 409 root_not_ready, and the row no longer shows "Game reviews start once their permission lists are pinned". Tests use the fake claude script and check the exact argv and lists.

## Why

Job 573 (#51) polls and shows game PRs but starts no runs for them until these lists are pinned; until then Kessa PRs are only listed, never reviewed or merged from PRWatch.

## Notes

Decision on job 573: build now, runs later. Game auto-merge stays off by default and needs ci exactly true.
