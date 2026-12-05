# 066 Test a trusted auto-merge by hand after the release with #54

As the user, I want to see a clean round of a trusted author merge on its own with the setting on and wait for my tap with it off, so that I know the auto-merge setting works end to end.

Category: test

## What

After factory#128 and PRWatch #54 are released and installed: open a small PR from a trusted account. With Merge clean rounds of trusted authors on their own turned on, a clean round merges without a tap. Turn it off, open another one: the clean round waits for the Merge tap and merges only after it. Note cost and status rows.

## Why

The end-to-end test #11 never saw a trusted auto-merge: both trusted rounds had findings. Until it is seen working, the setting is only trusted on paper.

## Notes

Follow-up of #11 (2026-12-05).
