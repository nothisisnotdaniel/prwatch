# 053 Keep PR reviews working while the keychain is locked

As the user, I want PRWatch to review pull requests while my Mac is locked, or to wait until it can, so that a locked keychain does not cost a review.

Category: bug

## What

The review run fetches the PR over SSH, and SSH can need the key's passphrase from the keychain. Make the fetch work while the keychain is locked. If that is not possible without weakening the key or storing a secret, check before starting claude whether the repository can be reached (with a short timeout and without a prompt), wait while it can't, show why on the PR row, and try again on a later poll. A head that was only waited for is not recorded as reviewed, and waiting costs no tokens. Never store a passphrase or token, and never weaken the key or the keychain settings.

## Why

On 2026-11-29 at 03:52 the review of Context #7 ended after 10 seconds without a round. ssh reached port 22, then its keychain lookup failed with 'keychain is locked (-25308)', it exited, and FETCH_HEAD was left empty in the same second. The run cost about $0.22 and the head was skipped from then on.

## Notes

Evidence: macOS log, ssh pid 51255 and secd, 2026-11-29 03:52:12. The ssh processes of the good review on 2026-11-28 at 23:52:08 and 23:52:10 made the same lookup and no keychain error was found for them. That pid 51255 was the PR fetch is inferred from the times, and why the keychain was locked (probably the screen lock) was not confirmed. ~/.ssh/config for github.com has UseKeychain yes and AddKeysToAgent yes; the runs looked in the keychain although an agent was running, and why the agent did not serve the key is not known. #52 covers runs that end without a round; this item covers the cause.
