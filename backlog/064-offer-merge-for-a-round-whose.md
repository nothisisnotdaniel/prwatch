# 064 Offer Merge for a round whose only findings are nits

As the owner, I want the Merge tap on a reviewed PR whose reviewers found only nits, so that I can merge it from the phone and its nits go to the backlog.

Category: feature

## What

PrActions offers `merge` for a current round that `job.py pr poll` reports as nit-only (factory#171), as it does for a clean round today, and the row says how many nits will go to the backlog when it merges. Trusted auto-merge (autoMergeTrusted) still only merges clean rounds with no nits, so a trusted author's nit-only round gets the Merge tap too (today a trusted author never gets Merge while autoMergeTrusted is on); it must never sit with neither an auto-merge nor a Merge tap. A round with a blocking finding or a failed check still gets no Merge.

## Why

In the end-to-end test (#11), Times#3 from a fork passed security and code twice, but each round had one nit, so no Merge button appeared and the Merge tap could not be tested.

## Notes

Today: PrActions.For adds Merge only for `round is { Current: true, Clean: true }` (src/PRWatch/PrActions.cs). Needs the nit-only field from factory#171.
