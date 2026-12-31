# Review tag

Several of the user's machines can run PRWatch on the same repositories. Before a review or merge run, a machine puts
its own label on the PR, so that only one of them works on it, and it reads what the others posted there before. The
rules are in `ReviewTag`, the calls in `GitHubCalls` (program 6), the earlier reviews in `EarlierRounds` (all in
`src/PRWatch.Worker/`). PRWatch never writes a comment.

## The label

- A worker makes a GUID once and keeps it in `machine-id` in its data folder (`0600`). A file that can't be read or
  isn't a GUID gives no claim; it is never replaced. The data folder must be `0700`, or every PR waits as `tag_failed`.
  Calls in one worker take turns, so none sees a file that is still being written.
- The label is `prwatch: <name> <first 8 hex digits of the GUID>`, for example `prwatch: pi 3f2a91bc`. `<name>` is the
  paired name, else `RemoteForms.DefaultName`, with runs of spaces made one, cut to 32 characters and trimmed; `worker`
  if nothing is left. Two machines with one name have two labels.
- Its description holds the full GUID and, after a renewal, the PR number and a time. Only its own worker writes, sets
  or removes a label.
- A **tag** is a label on the PR that starts with `prwatch: `. Its age counts from its newest `labeled` event, or from
  the time in its description when that is later, names this PR and is at most a minute ahead. Under 30 minutes it is
  **live**. A tag whose newest event is missing or is a removal (a read that lags) counts as live and as the first.
- "Now" is the `Date` header of GitHub's answer, never the machine's clock. PRWatch parses it and writes the time into
  the description in its own fixed form (`yyyy-MM-ddTHH:mm:ssZ`); a text in any other form is no time, and nothing of
  the header is copied.

## The claim

After the [repository check](repository-check.md) and before every review or merge run (a cancel needs none):

1. Read the own label. If its description holds another GUID, stop and write nothing.
2. Read the PR, its labels and its events. The PR's URL and head must be the pick's. Take the own label off if a crash
   left it there. Stop if another tag is live, or if another machine's round covers the head and nobody asked for the
   run.
3. Create the own label if there is none and add it to the PR. After 15 s (`SettleTime`) read the labels and then the
   events again. Among the live tags the lowest `labeled` event id wins; the own tag counts only with the event of this
   add.
4. Read the rounds again and write them for the review. Then the watcher judges settings, jobs, status and the PR's
   requests again, as after the check, and starts only the same PR and head.

A PR without a claim waits with one of the codes below: no ledger entry, no run entry, and a request or tap stays. The
next due PR can start in the same poll, and a later poll tries again.

| Code | When | Row text |
|---|---|---|
| `tagged` | another machine's tag is live, or was first | Waiting: `<name>` is working on this pull request. |
| `reviewed_elsewhere` | another machine's round covers the head | Reviewed by `<name>`. Tap Review to review it here too. |
| `tag_failed` | a call failed, was too long or unreadable; no usable `machine-id`; the own label has another GUID; the PR's URL or head changed; the own label is gone and no other tag is live; `earlier-rounds.md` can't be written or deleted | Waiting: the tag on GitHub couldn't be read or set. PRWatch tries again at a later poll. |

`<name>` (`waitingOn` in the status and `/api/prs`) is the name in the other label, shown only when `RemoteForms.IsName`
accepts it, else "another machine". The line about an expired tap ([Signed requests](signed-requests.md)) replaces a
waiting line, and the `reviewed_elsewhere` line goes while a tap is pending.

Before the claim the watcher asks the runner whether it could start at all (`CanStart`: the settings, the brake, the
model, `claude`, `gh`, the update lock). If not, no label is set and the PR gets no code: the status shows the reason.

### If a row stays on `tag_failed`

PRWatch tries again at every poll, but these causes don't go away by themselves. Check them on the machine that runs
the worker; its data folder is `~/Library/Application Support/PRWatch/`:

- `gh auth status` shows no login, or the login has no write access to the repository, so it can't create or set
  labels: sign in again, or give the login write access.
- The data folder is open to others: `chmod 700` it.
- `machine-id` is damaged or can't be read, or the own label on GitHub holds another GUID: delete `machine-id`.
  The next claim makes a new one, and with it a new label; the old label can be deleted on GitHub.
- `factory/prs/<repo>-<n>/earlier-rounds.md`, or a folder on the way to it, is a link or can't be written: remove the
  link or fix its permissions.
- The PR's history is too long to read (see "Known limits"): run its review by hand.

## Renewals and the 25 minutes

- Every 5 minutes the run's machine reads that its label is still on the PR and writes the PR number and that answer's
  time into the description. After a failure it tries again a minute later.
- A claim holds for 25 minutes (`RunTime`), counted from before its first read, then from before the read of the last
  answered renewal, with this machine's clock, which counts sleep. A negative span counts as over. It is checked right
  before a start, right after it and then every 10 s.
- When the claim is over or the own label is gone, the run is killed with its tree and recorded as `stopped`. The next
  poll judges it like any other run (`RunJudge`): a review without a finished round failed, and for a trusted PR with
  auto-review on PRWatch starts it once more, through a new claim. After that only a Review tap or a push starts one.
  A merge run is never tried again by itself. So taking the label off by hand doesn't stop a review for good.

## Taking the label off

Every end of a claim or run takes the own label off, after the process tree has ended, except when step 1 stopped the
claim or the label couldn't be created. A 404 means it is off already. The runner stays busy until the call is done. A
failed take-off changes nothing: the tag runs out by itself, and it doesn't block its own machine.

## Program 6

The `gh` and environment of program 4, cwd the project's repo, stdin closed: `gh api --include --hostname github.com`
with fixed paths of `repos/{owner}/{repo}` (`gh` fills them in from the folder) and `user`.

| Method | On |
|---|---|
| `GET` | the pull request; its issue labels, events and comments; the repository's `activity`; the own label; `user` |
| `POST`, `PATCH` | the own label |
| `POST`, `DELETE` | the own label on the PR's issue |

- Arguments vary only by PR number, page number and the own label's name and description. No text from GitHub is ever an
  argument, and no output is stored (the earlier rounds aside), shown or logged.
- 15 s per call, then it is killed with its tree; 1 MiB per answer; 10 pages of 100 per list. A longer list is
  unreadable.
- Comments: 100 pages of 10 with 4 MiB per answer, read only when the events name another `prwatch: ` label.
- `activity`: only the newest 100 entries, in one call.

## Earlier rounds

A round of another machine is an issue comment by the login of `gh api user` with the headings `## Checks`, `##
Blocking` and `## Nits`, posted between the `labeled` and `unlabeled` events of another `prwatch: ` label (without an
`unlabeled`: until now). It covers the head when that `labeled` event is later than the newest `activity` entry whose
`after` is the head; without such an entry it covers nothing, so the PR is reviewed.

Before a review run PRWatch writes the rounds to `factory/prs/<repo>-<n>/earlier-rounds.md` of the root, through
no-follow folder handles: the newest 10, the oldest first, at most 64 KiB each and 256 KiB in all, without control
characters and invisible format characters, each in a fence longer than any in its text, below a line that says they
are data. Only then the run's `--append-system-prompt` ends with one more fixed sentence (`EarlierRounds.Sentence`).
Without rounds, and for a merge, an old file is deleted and the arguments are the ones without the feature.

## Known limits

- **A worker that is killed** with nothing beside it to end its run may leave `claude` running without renewals. After
  30 minutes another machine can take the PR over while that run still works.
- After a crash or a failed take-off the other machines wait until the tag runs out (30 minutes).
- A machine that wakes after the 25 minutes can have its run for up to 10 s more.
- A removal that lands more than 15 s after its call was killed can take off the tag of a later claim. The next renewal
  finds that and ends the run.
- At most 1000 events and 1000 comments of a PR can be read (10 pages of 100, 100 pages of 10). A PR with more waits as
  `tag_failed`. Each claim adds two events.
- After a machine gets another name, its old label counts as another machine's.
- Two machines with the same name and the same first 8 digits (1 in 4 billion): the second one starts nothing in that
  repository until its `machine-id` is deleted. A copied data folder counts as one machine: never run two workers on
  copies.
- A `/factory pr` run started by hand sets no tag.
- After a takeover, the crashed machine's tag stays open. That machine's own later rounds can fall in that time; the
  machine that took over then hands its own rounds to itself, which is harmless.
- The second machine's review counts its rounds from 1 (factory item 286).

## The tests

`ReviewTagTests` (several machines, `TagMachine`, on one `FakeGitHub` with a fake clock), `EarlierRoundsTests` and
`GitHubCallsTests` (fixed arguments and limits with a fake `gh`). `FakeReviewTag` stands in elsewhere. No test reaches
GitHub.
