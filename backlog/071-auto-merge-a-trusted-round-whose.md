# 071 Auto-merge a trusted round whose only findings are low-severity nits

As the owner, I want PRWatch to auto-merge a trusted author's reviewed PR when its only findings are low-severity nits, so that I don't have to tap Merge for trivial nits.

Category: feature

## What

When autoMergeTrusted is on, PRWatch starts the headless merge for a current round that `job.py pr poll` reports as nit-only with only low nits (factory#177), as it does for a clean round today. The row says how many nits went to the backlog. A round with a normal nit, a blocking finding or a failed check is not auto-merged and keeps the Merge tap from #64. The runs-per-hour brake applies as for any other merge.

## Why

Without it, factory#177 has no effect: PRWatch only starts auto-merges for clean rounds, so a trusted PR with one trivial nit still waits for a tap.

## Notes

Needs factory#177 for the low-nits field and the headless gate. Builds on #64 (Merge tap for nit-only rounds).
