# 054 Make the auto-merge setting decide whether a clean trusted PR merges

As the user, I want the setting 'Merge clean rounds of trusted authors on their own' to decide the merge, so that with it off I merge every PR myself.

Category: bug

## What

With autoMergeTrusted off, a headless review of a trusted author's PR that ends clean must not merge: it stops, keeps the round and waits for the Merge tap, as a clean round of an untrusted author does. With it on, it merges as today. job.py must enforce this, not only the skill text, and a run that can't read the choice must not merge.

## Why

The setting only decides whether PRWatch shows the Merge button. ClaudeArgs passes nothing about it to the run, and the headless part of the factory skill (H4) and job.py pr merge merge every clean round of a trusted author. A user who turns it off still gets merges.

## Notes

Found on 2026-11-29 in PRWatch v0.1.0: the only use of AutoMergeTrusted outside Settings.cs is PrActions.cs:35. job.py and the skill belong to the factory, so this probably needs a factory item that comes first.
