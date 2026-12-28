# Repository check

Before every `claude` start, `RepositoryCheck` (`src/PRWatch.Worker/RepositoryCheck.cs`) checks only the PR
that would start next. It runs two programs, one after the other, within one limit of 15 s (`RepositoryCheck.Timeout`):

1. Program 3: `git ls-remote --exit-code origin refs/pull/<n>/head`, cwd the project's repo (the root for
   `factory`), stdin closed.
2. Program 4, only after program 3 exited 0: `gh api --hostname github.com --method GET --silent user`, cwd the
   root, stdin closed. It makes `gh` read its login, since `ls-remote` needs no login for a public repo.

Both are the first `git` and `gh` on `FIXED_PATH` (a `dev` build given `--ToolPath` looks in that folder first), get
only the environment of `GitAccess.SetEnvironment` and have their output read up to 64 KiB per stream
(`RepositoryCheck.MaxOutputBytes`) and thrown away, never stored, shown or logged. Only the exit code picks the
waiting code.

## Waiting codes

A failed check starts nothing, uses neither the ledger, a run entry nor the request, and stores the code as the
PR's `waiting` (`PrWaiting.All`); a later poll tries again. The web app shows the fixed text of `Waitings` in
`app.js` through `textContent`.

| Outcome | Code | Row text |
|---|---|---|
| Both exit 0 | none, the claim follows (a cancel starts at once) | |
| `git` or `gh` missing, no usable `gh` path, unknown project, bad number, a project folder without its own `.git` | `unreachable` | Waiting: the repository can't be reached. PRWatch tries again at a later poll. |
| `git ls-remote` exits non-zero (no `gh` runs) | `unreachable` | as above |
| `git` or `gh` fails to start, prints more than 64 KiB on a stream, or a pipe fails | `unreachable` | as above |
| `git` or `gh` still running at 15 s (killed with its tree) | `timeout` | Waiting: GitHub didn't answer in time. PRWatch tries again at a later poll. |
| `ls-remote` passed, `gh api user` started, its output was read to the end and it exited non-zero | `login_check_failed` | Waiting: the GitHub login check failed. Check `gh auth status`. PRWatch tries again at a later poll. |

The `login_check_failed` text names a check that failed, never a wrong login: a GitHub API outage fails the same
way. Every non-zero `gh` exit gives it, also a `gh` killed by a signal from outside PRWatch. Cancelling the check
(the app stops) kills the running program and throws instead of returning a code.

After a passed check the PR is claimed with this machine's label. Without a claim it waits with `tagged`,
`reviewed_elsewhere` or `tag_failed`; [Review tag](review-tag.md) tells when, with their row texts.

`/api/prs` shows `root_not_ready` (never stored) for a PR of a root whose argv is not pinned; it is not a check
outcome.
