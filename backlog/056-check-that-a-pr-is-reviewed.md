# 056 Check that a PR is reviewed while the Mac is locked

As the user, I want to see one whole review run while my Mac is locked, so that I know #53 works from the launch agent.

Category: test

## What

After a PRWatch release with #53 is installed: lock the screen, let one PR of a private repository be reviewed, unlock and look for its comment on GitHub. If it is missing, note the row's state and text in PRWatch.

## Why

The measurements of #53 ran in a shell on a locked Mac, not in the launch agent, and covered reads only: no comment, no merge, no whole review, no locked keychain, and no run right after a reboot.

## Notes

By-hand check from the spec of job 497-review-while-locked. A public repository proves nothing about git's login: it can be read without one. The login check does not prove write permission, so only the comment does.
