# 075 Say on the game root that low-nit rounds still need the Merge tap

As the person watching PRs, I want the game root's auto-merge label to say that only clean rounds merge on their own there, so that I don't wait for a low-nit game round that will never merge without my tap.

Category: ux

## What

Under the game root's auto-merge setting, add a help line such as "Low-nit rounds merge on their own only on the claude root for now." Remove it once GameFactory's job.py pr merge honours FACTORY_PR_AUTOMERGE.

## Why

Job 576 (#71) gave the label the text "clean and low-nit rounds" for every root, but a game root only merges clean rounds on its own. Found by review-ux of job 576 (nit:low, index.html:100).

## Notes

Text and help line only; no behaviour change.
