# Waiting taps

A Review, Consent or Merge tap that is made while the worker is away waits for it: at most 24 hours, for that commit
only, and it counts at most once ([record 010](decisions/010-waiting-taps.md)). The page server only keeps the tap and
sends it. The worker alone decides whether it counts and never takes the page server's word for it. A Cancel, a
settings change and "Turn all off" never wait, a live tap that got `504 worker_no_answer` isn't kept either, and a
waiting tap can't be taken back. On Windows there are no taps.

## The form

The body of `POST /api/prs/review` or `/merge` with one more key (`TapBody`, `WaitingMark`):

```json
"waiting": { "id": "<32 random bytes, base64url>", "tappedAt": "2026-12-28T12:00:00.000Z" }
```

The page makes both. With Face ID the device signs the SHA-256 of these lines, joined by a line feed:
`PRWatch waiting tap 1`, the action, the machine's GUID, root, project, number, full commit, `tappedAt` and `id`
(`PasskeyRules.WaitingTapHash`, `waitingTapHash` in `app.js`), and `faceId.challenge` is the `id`. The first line
differs from a [live tap's](face-id-devices.md#how-a-tap-is-signed), so a signature of one kind never counts as the
other.

A worker that is away can't give out a challenge. `POST /api/prs/challenge` then answers what the page server last
heard from it: `{"waiting":true,"address","machine","credentials"}` (`WorkerState.WaitingSetup`), or
`503 worker_not_running` without that. It is in memory only, so after a restart of the page server no tap can be signed
until the worker was there.

## What the worker checks

In this order; the first code that fits is the answer, and all but `not_yet` are final:

| Check | Code |
|---|---|
| the form; a Cancel with `waiting` | `invalid_request` |
| the signature, when a live tap would need one, against the devices, address and GUID on the worker's machine now | the [Face ID codes](face-id-devices.md#how-a-tap-is-signed); `face_id_refused` for any changed value |
| the `id` is in `used-taps.json`, or that can't be told | `tap_used`, `used_taps_unusable` |
| `tappedAt` is 24 hours old or older | `tap_expired` |
| `tappedAt` is more than 5 minutes ahead of the worker's clock | `tap_clock` |
| no good poll of the root began after the worker first got this tap | `not_yet` |
| the pull request was tapped after `tappedAt`, or after this worker first received the tap, a Cancel included | `tap_replaced` |
| the checks of every tap | `unknown_pr`, `stale_request`, `base_refused`, the codes of the [signing key](signed-requests.md) |

Then the tap is carried out like a live one, with the worker's time. For `not_yet` the worker polls soon, so that it
knows the newest commit; when PRWatch is switched off or the poll fails, the tap goes on waiting.

**At most once:** the worker saves the `id` in `used-taps.json` before any final answer to a tap with a good
signature, and before the request file is written. A crash can lose a tap, but never run it twice, and a tap for an
older commit stays dead when that commit comes back.

## The files

Both are in the data folder, `0600`, and are read and replaced through `PrivateFolder` only. A linked, wrong-mode or
invalid file is never overwritten; a missing one is an empty list.

- `used-taps.json` (the worker, `UsedTaps`): the `id` and `tappedAt` of each tap with a good signature that got a
  final answer, for 48 hours after `tappedAt`. When it can't be read or saved, or holds 1000 entries, no waiting tap
  counts (`used_taps_unusable`).
- `waiting-taps.json` (the page server, `WaitingTapsFile`): for each tap the machine's id (`null` without
  `--RemoteWorkers`), root, project, number, action, commit, `id`, `tappedAt`, `faceId`, and `error` and `endedAt`
  once it ended. It holds no title, link, author or branch ([record 005](decisions/005-state-in-memory-only.md)). An
  ended tap loses its signature at once. It goes 24 hours after its end, or with the next tap for that pull request.

No signature, `id` or credential ID is logged.

## The page server

`WaitingTaps` saves a tap before the answer `202` with `"waiting": true`. It keeps nothing and answers:

| Code | When |
|---|---|
| 400 `invalid_request` | a wrong form |
| 409 `tap_clock` | `tappedAt` is more than 5 minutes off its clock |
| 409 `tap_waiting` | a tap for this pull request of this machine waits already |
| 409 `too_many_waiting` | it keeps 100 taps |
| 409 `face_id_required` | with `--RemoteWorkers`, a tap without `faceId` |
| 500 `not_saved` | the file can't be read or saved |

These checks only give the user an early answer.

It sends a machine's taps to that machine only, the oldest first and one at a time: when it connects, when a tap is
kept while it is connected, and every 10 s while one waits. `not_yet`, no answer or an unknown code keeps the tap for
the next try, an accepted tap goes, and every other code ends it. A tap that is 24 hours old is never sent. Removing a
machine deletes its taps.

`GET /api/waiting-taps` (the page's token, [`?worker=`](several-workers.md)) works without a worker and without a
state: `{"taps":[{"root","project","number","action","commit","tappedAt","expiresAt","state","error"}]}`, where
`state` is `waiting`, `expired` or `ended`. It never gives a signature or an `id`. An unusable file gives `500
waiting_unreadable`.

## The page

- With Face ID the page asks once and sends the tap as a waiting one. Without it, Consent and Merge keep their second
  tap, and the page sends the tap again with `waiting` only after `worker_not_running`.
- The pull request's row says which tap waits, for which commit and until when, that it expired, or why it ended (a
  fixed text for each code). While the worker is connected, a waiting tap's text says that it needs a successful check
  of GitHub with PRWatch on. For `tap_used` the text says that the tap may have started, because the answer to the
  first try can be lost after the worker carried it out. A tap without a row, as after a restart of the page server,
  shows in its machine's block.
- While the worker is away, a pull request with a waiting tap offers no Review, Consent or Merge.
- A Cancel and a settings change ask for no Face ID and say that nothing was sent or saved.

## Known limit

The tap's time is the one that the device signed, because an absent worker can't give out anything fresh. A tampered
page could have a time in the future signed and hold the tap back until then. The tap still counts only once, and only
for the commit that the user confirmed.

A later tap, such as a Cancel, replaces a waiting one by the worker's own order once the worker received the waiting
tap. Before that only the clocks decide: when the device's clock is ahead (at most 5 minutes count), a Cancel within
that gap that the worker recorded before it first received the waiting tap doesn't stop it. The order is only in
memory, so after a restart of the worker this also goes for a Cancel that came before the restart.
