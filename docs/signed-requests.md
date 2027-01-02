# Signed requests

The Game Factory accepts a merge request, or a review request with consent, only when it is signed with its key. The
worker signs such a tap at the moment it carries it out. The contract is `docs/pr-consent.md` in the
`nothisisnotdaniel/GameFactory` repo; it decides over this page. The Claude factory refuses signed requests, so a tap
for a `claude` root stays as it was, and no key is looked for.

## Which form a tap gets

Only for a `game` root, and only for a tap that got past the check of its Face ID signature
([Signed taps](face-id-devices.md#signed-taps)): a tap from a remote page server always needs one, a tap from the page
server on this machine once a device was registered. A refusal is a 409 with the code.

| Tap | Key | Form |
|---|---|---|
| Cancel, Review without consent | not looked at | unsigned |
| Merge, Consent | absent | unsigned |
| Merge, Consent | good | signed |
| Merge, Consent | there, but not usable | refused: `key_not_private` or `key_invalid` |

- A refused tap leaves no request file, no status and no tap. Only a [waiting tap](waiting-taps.md) has already saved
  its `id` in `used-taps.json`, so it never counts later. The page shows a fixed text for each code, without the key's
  path or content.
- `PageConnection` takes where a tap came from once for each connection. An unknown origin counts as remote, so it needs
  the Face ID signature, which proves that the tap is the user's.
- A poll, an automatic run, a retry and a restart write no request file and never read the key.

## The key

`<root>-factory-keys/pr-consent.key`, beside the root: 64 lowercase hex digits and an optional line end. In the Game
Factory `python3 factory/tools/job.py pr key` creates it; PRWatch never does. `RequestSigner` reads it for each tap that
needs it and clears it after use. `PrivateFolder.ReadKey` opens the folder and the file no-follow and checks kind, owner
and mode on the opened descriptors:

| Result | When |
|---|---|
| absent | the folder isn't there, or a good folder holds no key |
| `key_not_private` | the key or its folder belongs to another account, gives group or others any permission, or may not be opened |
| `key_invalid` | the key or its folder is a link or of the wrong kind, the content is anything else, or a call failed |

Only "absent" leads to the unsigned form. A key file with mode `0400` is fine.

## The file

A signed `request.json` has `action`, `headSha`, `consent`, `issuedAt` (UTC, whole seconds), `nonce` (32 hex digits, new
for each tap) and `mac` (HMAC-SHA256 in lowercase hex). It is written like the unsigned one: temp file and rename through
no-follow handles, mode `0600`.

## After 24 hours

The Game Factory accepts a signed request for 24 hours. The tap in the status therefore has `expiresAt`, 24 hours after
its `at`; an unsigned tap has none and never expires. `PrRules.ExpiredTap` calls a tap expired when its time has passed,
the PR still has the tapped head and nothing used the tap. It was used when

- a run that was handed a request for that head started at or after the tap, or
- a good poll that started after the tap and ended in time listed the PR at that head without a request. The poll then
  sets the tap's `taken`.

The worker works this out for every state it hands over, so it also shows while PRWatch is switched off and after a
restart; it is never stored. `GET /api/prs` has it as `requestExpired`: `merge`, `consent` or `null`. The row says
"Your Merge tap expired after 24 hours. Tap again if you still want it." (or "Consent"), in place of the waiting and
brake lines, and offers the taps the PR would have without a request. An expired request starts no run, and nothing signs
it again. A new tap or a new head ends it.

**The old file:** an automatic run would stop at an expired `request.json` without a review. After each good poll of
the `game` root, before anything starts, the watcher removes it, only when

- the PR is listed, its last tap is past `expiresAt`, and no run of the PR is going;
- the file is a regular one in the signed form, and its own `issuedAt` is more than 24 hours old.

Any other file stays, and a failed removal stops nothing. `Watcher.RequestGate` is held for the check with the removal
and for the write of a request with its tap, so a new tap's file is never removed.

## The tests

- `SignedRequestTests.cs`: the test vector, the forms, the key checks, the refusals and where the key must not appear.
- `SignedTapTests.cs`: where a tap came from, the expiry and the removal. `SignedTapWebAppTests.cs`: the texts in `node`.
- `TestKey` puts the contract's public test key, or a broken one, beside a root in a temp folder. No test reads or makes
  a real key.
