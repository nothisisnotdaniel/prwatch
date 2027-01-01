# PRWatch — conventions

Every factory agent reads this file before working on PRWatch. Keep it short and accurate.

- **What it is:** a small app on the user's Mac that watches the open pull requests of the factory and its
  projects and has them reviewed by the factory without anyone at the keyboard. It polls with `job.py pr poll`
  (no tokens while idle), starts one headless `claude -p "/factory pr --headless --project <P> <n>"` run per new or
  changed PR, merges clean rounds of trusted authors (write access) through that run, and shows everything in a
  web app (Mac browser and iPhone home-screen PWA) with the Consent and Merge taps for untrusted authors. It
  starts at login. It is the **only** program in either factory allowed to start `claude` on its own, and only for
  pull request reviews: `/factory pr` in the Claude workspace and `/game pr` in GameFactory, as the list under
  "Roots" says (the user's rule of 22 Nov 2026, extended to GameFactory on 1 Dec 2026). Never add any other kind of
  run, schedule, job or root.
- **Two programs:** the page server `PRWatch` (page, routes, port) starts the worker `PRWatch.Worker` (polls, checks,
  runs, settings, status; no port). "PRWatch" below means both unless a line names one; the rules on roots, requests,
  runs, the check, the brake and the data files bind the worker, those on access and shown text the page server, and
  the secrets rule both. With `--RemoteWorkers true` the page server starts no worker and serves those on other
  machines. See `docs/worker-link.md`, `docs/remote-worker.md` and `docs/several-workers.md`.
- **Stack:** .NET 10 ASP.NET Core minimal API on the **RoomKit core only** (the `RoomKit` NuGet package from the
  `nothisisnotdaniel/roomkit` repo, restored from GitHub Packages, source `github` =
  `https://nuget.pkg.github.com/nothisisnotdaniel/index.json` in `nuget.config`, which maps only `RoomKit` there and
  everything else to nuget.org; docs: `https://github.com/nothisisnotdaniel/roomkit/blob/main/docs/roomkit.md`).
  The worker is a generic host without Kestrel. No `FactoryModule`, no `IJobFormat`: the page server's `Program.cs` is
  `return RoomKitApp.Run(args, PrWatchApp.Options, PrWatchApp.Map, addServices: PrWatchApp.AddServices);`.
  Plain HTML/CSS/JS in `wwwroot` (no CDN, no build step, strict CSP), xUnit tests with `Microsoft.AspNetCore.Mvc.Testing`. No other package without a reason
  in the spec.
- **Names:** `AppName` "PRWatch", `ShortName` "PRWatch", `DataFolderName` "PRWatch", `SolutionFileName`
  `PRWatch.slnx`, `DefaultPort` **8101** (ControlRoom is 8100; only a `dev` build takes another
  one, with `--Port`), `ReleaseRepository` `nothisisnotdaniel/prwatch` (the GitHub repo is still to be created, see
  the backlog).
- **Test command:** `dotnet test` (from `PRWatch/`; `dotnet build` must stay at 0 warnings). Tests never read the
  real factory root, never start a real `claude`, `gh` or `git` against the network and never open a real port (the four
  exceptions use a free port of `127.0.0.1`: `TwoProgramsTests`, with stand-in tools, its Windows sibling
  `WindowsTwoProgramsTests` and `RemoteWorkerHttpsTests`, which start real programs, and `LinkNumberTests`, whose dial
  on one machine opens a listener): they build a temporary factory root with a fake
  `factory/tools/job.py` and a fake `claude` script on a test `PATH`, and host the app in memory. The in-memory harness is `tests/PRWatch.Tests/PrWatchFactory.cs` (own temp
  folder, `--TokenFile=<temp>/PRWatch/access-token`, `--environment=Production`, `Host: 127.0.0.1:8101`).
  Before the first `dotnet build` or `dotnet test` on a Mac (and after a RoomKit version bump), run
  `scripts/restore.sh` once (README "RoomKit"). It reads a classic PAT with only `read:packages` from the keychain
  (service `prwatch-github-packages`, stored with `-T ''` so every read shows a prompt; a denied prompt exits 1) or
  from `~/Library/Application Support/PRWatch/github-packages` (0600, but readable by any code running as the user) and sets
  `NuGetPackageSourceCredentials_github=Username=<user>;Password=<token>` for that one `dotnet restore` only. The PAT
  is never committed (no `packageSourceCredentials` in `nuget.config`) and never exported globally: a shell
  profile export would hand it to every process, including `/factory pr` test runs of untrusted PR code. CI uses
  `GITHUB_TOKEN` only on the `Restore` steps (jobs with just `contents: read` and `packages: read`); the next step,
  "Check the RoomKit package", runs `.github/scripts/check-roomkit.sh`, the one copy of the check for all eight jobs
  that restore (`RoomKitCheckStepTests`): it reads the version pinned in `src/PRWatch/PRWatch.csproj`
  (`Version="[x.y.z]"`), checks the restored `roomkit.<v>.nupkg` against `roomkit.sha256` and its build-provenance
  attestation from roomkit's `release.yml` on `refs/heads/main` (a merged pull request, GitHub-hosted runner) before any
  build. A RoomKit version bump changes both csprojs that pin it (page server and worker) and
  `roomkit.sha256` in the same commit.
- **Access:** as RoomKit gives it: loopback only (`127.0.0.1:8101`, another port only with `--Port` in a `dev` build),
  `HostCheck`, the bearer token on every `/api/` path (token in `~/Library/Application Support/PRWatch/access-token`),
  reached from the iPhone through `tailscale serve` (`--TailnetHost`). `/api/worker` is the worker's alone: it refuses
  every `Origin` and every `Host` but `127.0.0.1:<port>`. Only with `--RemoteWorkers true` (command line only, needs
  `--TailnetHost`) `/worker` replaces it, the one route that works without the token: it refuses every `Origin` and every
  `Host` but the tailnet name, and takes a worker only by a signature of its paired key. The worker dials only the page
  server on its machine or, once set, the HTTPS address (never with the token; an unusable address means no connection)
  and listens on no port. Never listen on `0.0.0.0` or a LAN address.
- **Safety rules** (reviewers enforce these; a change to any of them is high risk):
  - **Roots:** this fixed list in the code is complete; only the user adds a row. Below, "the root" is the root of the PR.

    | Kind | Review command | Branch PRs must target |
    |---|---|---|
    | `claude` | `/factory pr --headless --project <P> <n>` | `develop` or `main` (a release) for every project |
    | `game` | `/game pr --headless --project <P> <n>` | `develop` or `main` (a release) |

    - The settings hold at most one path per kind. They name the kind, never a command, a flag or a tool list.
    - The roots' paths and the `claude` program change only with the command `paths` on the worker's machine, never from a
      page ([Folder paths](docs/settings-paths.md)). Once a device was registered on the machine, every settings change
      needs a Face ID signature that the worker checks, only "Turn all off" doesn't until #157; before it a page server
      on another machine may only switch PRWatch off ([Face ID](docs/face-id-devices.md)).
      Every root is validated as `factoryRoot` was (path, projects and mode against that root's own folder); an
      unknown kind or an invalid root starts nothing.
    - PRs, status, picks, requests and taps are keyed by kind and project (both roots have a project `factory`).
      A request, consent or tap for one root never counts for the other, and a project name is matched only against its own root's list.
    - A root that fails to poll shows an error and starts nothing; the other root goes on.
    - Shared by all roots: one `claude` run at a time, the token brake, the off switch, "needs login" and the update lock.
    - Per root: auto-review and auto-merge. Auto-merge is off for a newly added root; the existing root keeps its settings.
    - A PR of a project without CI never merges on its own, whatever the settings say. For `game` unknown counts as
      no CI: only a poll `ci` of JSON `true` lets it merge on its own. For `claude` a missing `ci` field passes until
      the factory's `pr poll` reports `ci` (the user's decision of 6 Dec 2026); any present value but `true` blocks.
    - Both rows are pinned (program 2): `game` PRs start `/game pr` runs as `claude` PRs start `/factory pr` runs
      (job 574). `RootKinds.IsReady` and the `root_not_ready` path stay for any future row without a pinned argv,
      which starts nothing.
  - **What PRWatch writes:** only its own files in `~/Library/Application Support/PRWatch/` (settings with
    their lock file `.prwatch-settings.lock`, status, usage ledger, logs, and the update lock
    `.update.lock/prwatch-run` for the whole of every `claude` run: a folder made with libc `mkdir`,
    touched every 10 min, deleted only while it holds PRWatch's marker and never through a symlink; a lock without the
    marker is the updater's and is never changed; the marker names its owner
    (PID and start time); a lock is removed at start only when that owner is gone, and a run's end removes only the
    lock whose marker names the current process) and the request files
    `factory/prs/<repo>-<n>/request.json` of the root (atomic write: temp file in the same folder, then rename; never
    through a symlink; written relative to no-follow folder handles). Of the request files it deletes only an expired
    one that it signed itself, in a `game` root ([Signed requests](docs/signed-requests.md)). For a review it also
    writes or deletes `factory/prs/<repo>-<n>/earlier-rounds.md` of the root (the reviews of the user's other
    machines, fenced as data, never through a symlink). On GitHub it writes only its own label (`prwatch: <name> <8
    digits>`), never another machine's; its GUID is in `machine-id` (`0600`, data folder `0700`). It never writes job
    records, backlogs, reviews, comments or any file in a project repo or a root, those two files aside. The files
    for Face ID are `device-request.json` (the worker), `devices.json` and `face-id-address.json` (only the command
    `devices`) and the marker `face-id-required.json` (both; never deleted), all `0600`, with their lock file
    `.prwatch-devices.lock`. For a worker on another machine the worker's own files are also `page-address.json` and
    `worker-key.pem`, the page server's `workers.json` (all `0600`, in a `0700` folder); the page server never writes a
    state that a worker reported, and no key or pairing code is logged. For taps that wait
    ([Waiting taps](docs/waiting-taps.md)) the page server writes `waiting-taps.json` and the worker `used-taps.json`
    (both `0600`).
  - **Processes:** PRWatch runs exactly six programs: the page server only the worker (program 5), the worker only
    programs 1 to 4 and 6. Each has a fixed `ProcessStartInfo.ArgumentList`, never
    through a shell, never with an argument taken from a request except a PR number (digits only, checked) and a
    project name (matched against the discovered project list); program 6 also takes a page number and this machine's
    own label:
    1. `python3 factory/tools/job.py pr poll` (cwd the root; on Windows the system folder, never a root, because Windows
       looks for a plain `git` in the working folder too), once per root, to read its PRs. Every other git and gh
       call stays inside `job.py pr`; PRWatch itself runs only programs 3, 4 and 6. On Windows only programs 1 and 5
       run, with their own fixed folders and variables ([Windows](docs/windows.md)).
    2. `claude -p "<the review command of the root's kind>"` (the `Roots` list, nothing else) with, for `claude`, the flags measured by factory job 408 and
       narrowed by job 412 (`factory/tools/prwatch_smoke.py`: `claude_argv`, `ALLOWED_TOOLS`,
       `DISALLOWED_TOOLS`, `HEADLESS`): `--model <reviewer mode>`, `--output-format stream-json --verbose`,
       `--no-session-persistence`, `--permission-mode dontAsk`, `--permission-prompts none`,
       `--max-budget-usd <cap>`, `--append-system-prompt <HEADLESS>` (plus one fixed sentence, `EarlierRounds.Sentence`,
       only when `earlier-rounds.md` was written for this run), `--add-dir <prs dir>`, `--allowedTools …`,
       `--disallowedTools …`. Keep PRWatch's lists byte-equal to `prwatch_smoke.py`'s (`allowed_tools(repo, number,
       job)` at `2c54b80`); a test pins them. The `--allowedTools` list gains `Read(factory/jobs/<job>/**)` as its last
       rule only for the PR's polled `job` when `PrRules.IsJobId` accepts it (a full match of job.py's `JOB_ID`,
       checked again inside `ClaudeArgs.AllowedTools`, which throws for any other value); never for any other text.
       `game` gets its own lists in `GameArgs` (pinned literally by `GameArgsTests`); they name only paths in the
       GameFactory root and its PR folder, read no job folder and have no `Bash(*--go*)` rule (the game skill's Merge
       tap path needs `pr merge --go <n>:<headSha>`, which GameFactory's job.py checks against its used-request log).
       GameFactory's `job.py pr merge` never reads `FACTORY_PR_AUTOMERGE`, so the deny list ends with
       `Bash(*job.py pr*merge*)` (also the quoted, spaced and option-first forms) unless the run would get
       `FACTORY_PR_AUTOMERGE` or is handed a `merge` request whose last tap is a Merge tap for the pick's head
       (`ClaudeReviewRunner.IsMergeTapForHead`). Still open until GameFactory reads `FACTORY_PR_AUTOMERGE`: a word
       split by quotes (`mer"ge"`) passes a text rule, and a push after the run started leaves the lifted rule to
       the game skill's stop on a stale request (`job.py pr request` exit 8).
       GameFactory has no file holding these lists yet; until it does, `GameArgsTests` is the pin, and once it does
       the lists are kept byte-equal to it. Neither kind ever falls back to the other's lists. Never
       `--dangerously-skip-permissions`, `--allow-dangerously-skip-permissions` or `--bare`.
    3. `git ls-remote --exit-code origin refs/pull/<n>/head` (`RepositoryCheck`; the first `git` on `FIXED_PATH`,
       in a `dev` build given `--ToolPath` first in that folder; cwd the project's repo, the root for `factory`, stdin
       closed) before every `claude` start. A project folder without a `.git` of its own (a file, or a folder git
       accepts as a repo) fails the check unrun, because git would search on upwards to the factory root.
    4. `gh api --hostname github.com --method GET --silent user` (`RepositoryCheck`; the first `gh` on `FIXED_PATH`,
       with the same `--ToolPath` exception; cwd the root, stdin closed), after program 3 passed: an authenticated
       request that makes `gh` read its login from where it keeps it, since `ls-remote` needs no login for a public
       repo. Never a `gh` command that prints the token.
    5. `PRWatch.Worker` beside the page server (`WorkerProcess`; `dotnet PRWatch.Worker.dll` when that runs under
       `dotnet`), with only `--TokenFile`, `--FactoryRoot`, `--PollTimeoutSeconds`, `--RunTimeoutSeconds`, `--Port` and
       `--ToolPath`, each only when given, and only `HOME`, `USER`, `TMPDIR` and `PATH` = `FIXED_PATH` as environment.
       The token is never an argument: the worker reads its file. One worker at a time; what is left of its process
       group is killed before the next one starts.
    6. `gh api --include --hostname github.com` (`GitHubCalls`; the `gh` and environment of program 4, cwd the
       project's repo, stdin closed) with fixed paths only: reads of the PR, its labels, events and comments, the
       repository's activity, the own label and `user`; writes of the own label and of it on the PR, never a comment.
       15 s and 1 MiB per call (4 MiB for comments), then killed. Its output is data: never an argument, never logged,
       kept only in `earlier-rounds.md`. Details: [Review tag](docs/review-tag.md).
    Only when 3 and 4 both exit 0 and the claim (program 6) holds does the run start; a cancel needs no claim. 3 and 4
    together get 15 s; then, at 64 KiB of output on a stream, or when the app stops, the running one is killed with
    its process tree. The output of 3 and 4 is thrown away, never stored, shown or logged, and no token is in an
    argument, a file, a log or the UI.
  - **Environment of the `claude` run:** only `HOME`, `USER`, `TMPDIR`, `FACTORY_PRS_DIR`,
    `FACTORY_PR_HEADLESS=1`, `FACTORY_PR_AUTOMERGE=1` (only while the root's auto-merge is on at the run's start
    and the PR is no release, neither in the pick nor in the stored status; else left out, never `0`, never taken
    from PRWatch's own environment), the git variables below and `PATH` =
    ControlRoom's `FIXED_PATH`
    (`/usr/local/share/dotnet:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin`); cwd the
    root; `FACTORY_PRS_DIR` is the root's own. Nothing else from PRWatch's own environment is passed on. The `claude` binary is an absolute path from
    the settings, checked at start (a missing or non-executable file shows "claude not found", no run).
  - **Git over HTTPS (`GitAccess`):** the `claude` run and the check's `git` and `gh` (which else get only `HOME`, `USER`,
    `TMPDIR` and `PATH` = `FIXED_PATH`) get `GIT_TERMINAL_PROMPT=0` and `GIT_CONFIG_COUNT=4` with, in this order,
    `url.https://github.com/.insteadOf` = `git@github.com:` and = `ssh://git@github.com/`, an empty
    `credential.helper` (drops every configured helper) and `credential.https://github.com.helper` =
    `!'<gh>' auth git-credential`, so a fetch needs no SSH agent. `<gh>` is the first executable `gh` in
    `FIXED_PATH` (in a `dev` build given `--ToolPath` first in that folder); without one, or with a `'` in its path,
    nothing starts. `SSH_AUTH_SOCK`, `GH_TOKEN`, `GITHUB_TOKEN` and `GIT_SSH_COMMAND` are never passed. The poll gets
    none of these variables.
  - **Consent and merges:** PRWatch never decides them in code. An untrusted author's tests run only after the
    user taps Consent (a `review` request with `consent: true` for the current `headSha`); an untrusted clean
    round merges only after a Merge tap (a `merge` request for that head). Every request names the `headSha` the
    user saw, so a push after the tap makes it stale (`job.py pr request` exits 8). Each Merge, Consent, Review and
    Cancel tap needs a Face ID signature that the worker checks itself: always through a remote page server, on this
    machine's own page once a device was registered, never again the token alone
    ([Face ID](docs/face-id-devices.md)). A Review, Consent or Merge tap made while the worker is away waits at most
    24 hours, and the worker alone decides whether it counts, at most once ([Waiting taps](docs/waiting-taps.md)).
    Automatic reviews, retries and merges need none. In a `game` root a Merge or
    Consent is signed with the Game Factory's key, at the user's tap only, never for a retry or an automatic run; a key
    that can't be used refuses the tap. Without a key
    they stay unsigned; requests to a `claude` root always do. Only the worker reads the key: it never reaches the page
    server, a log, an environment variable or a process argument. A signed tap expires after 24 hours. Auto-merge for
    trusted authors is a setting per root, off by default: `job.py pr merge` merges a trusted clean round headless
    without a `merge` request only when the run's environment holds `FACTORY_PR_AUTOMERGE=1`, and the deny list forbids
    the agent to set it. A release (`PrRules.IsRelease`: polled base exactly `main` or the poll's `release` true; either
    signal is enough) merges only after a Merge tap for the head the user saw, whatever the settings say: its current
    clean round offers Merge ("Merge release") under the tests rule below and its run never gets
    `FACTORY_PR_AUTOMERGE`. A current clean or nit-only round, a release's included, offers Merge only when its tests
    verdict is exactly `pass` or `none` (`PrActions.For`, ordinal); `fail`, a missing verdict or any other value offers
    no Merge and no new row text (the tests verdict already shown is the reason). A nit-only
    round (poll `clean` false, `nitsOnly` true, `nits` an integer from 1 to 20; `PrRules.IsNitsOnly`) merges only on
    a Merge tap, never on auto-merge: its current round offers Merge for every author whatever `autoMergeTrusted`
    says, and the row shows how many nits go to the backlog (only the checked count, fixed texts). The one exception
    is a low-nit round (also `lowNitsOnly` JSON `true`; `PrRules.IsLowNitsOnly`) of a `claude` root: `job.py pr merge`
    merges it headless under `FACTORY_PR_AUTOMERGE=1` (factory#177), so when `PrRules.MergesAlone` holds (trusted,
    `autoMergeTrusted` on, `ci` passes `MayAutoMerge`, no release, round current) it offers no Merge, as a clean
    round, and the row says the nits go to the backlog "when it merges on its own". A `game` root's low-nit round
    keeps the Merge tap until GameFactory reads `FACTORY_PR_AUTOMERGE`; a missing or malformed `lowNitsOnly` is
    false.
  - **Untrusted text:** PR titles, authors, bodies and `claude` output are shown as text only (`textContent`,
    never `innerHTML`), capped in length, and never put in a URL, a log line, a file name or a command.
    The only run text stored is a review run's `reason`: the last `result` event's text after `RunReason.Sanitize`
    (secrets that invisible or non-ASCII characters split are redacted first, then everything but printable ASCII
    becomes a space, then secrets are redacted (after an `authorization` key, the whole rest of the text), all before
    the cap of 300 characters; sanitized again on load, the 20 newest,
    dropped once the run is judged not failed). It is shown with `textContent` and read for no decision; stderr and
    the text of an `auth` run are never stored, and no reason is logged.
    A polled round's `reuse` reasons (gh-supplied text) are kept the same way: strings only, the first 5, each
    through `RunReason.Sanitize`, shown only.
  - **Reading `factory/prs/<repo>-<n>/state.json`:** read-only, at most 1 MiB, every path component below the root
    opened no-follow (`FolderHandleWriter.ReadNoFollow`), only to see whether a run stopped on purpose. A missing,
    linked or invalid file is no evidence; its text is never shown, stored or logged.
  - **Secrets:** the token, the Claude login and any `CLAUDE_CODE_OAUTH_TOKEN` are never logged, shown or cached
    by the service worker. PRWatch does not store a Claude credential; it uses the keychain login.
- **Watcher rules:** poll every 5 min (setting); start a review only for a PR whose `headSha` has had no new push
  for 10 min (setting) and whose round is missing or not `current` (a `review`, `merge` or `cancel` request from
  `POST /api/prs/<action>`, written by `RequestWriter`, skips the round, trust and same-head rules, but only once per tap: a request counts as no request and shows as `requestUnused` when the PR's last tap (`taps` in the status) named another head, or when its last run was handed a request and there is no tap or that run was for the same head and started no earlier than the tap); one run at a time in total, never while a
  factory job of that project is in `spec`, `build`, `review` or `approve` (read-only, 64 KiB, every path
  component below the root opened no-follow, `FolderHandleWriter.ReadNoFollow`, check of the root's
  `factory/jobs/*/state.json`; skip `job_active`), except for a project whose row in the root's
  `factory/projects.json` (read-only, 64 KiB, no-follow, only `merge` read, never stored, shown or logged) has
  `merge` the exact string `"pr"`: its jobs have their own worktrees, so its PRs start as usual, but never a
  release PR (`PrRules.IsRelease`) while the job is active, request or not; anything else, a missing, linked or
  invalid file included, counts as local; and never while the off switch is set or the token brake holds. A run's exit and
  its stream-json `result` events are recorded in the status file.
- **Failed runs (`RunJudge`):** a round is finished for a head when it is the head's and the poll says `commented`
  (`current` is not enough). A successful poll judges each review run (request none or `review`; never `merge` or
  `cancel`) that had ended before it started, while the PR is listed with the run's head: no finished round means
  `failed: true` (`ok` becomes `no_round`), else `failed: false`. Stops on purpose are `failed: false`, from
  `state.json` only: a `stale` or `invalid` request recorded during the run, or a round that waits for consent.
  A failed run of a trusted PR starts once more on its own, under every rule above except the same-head and round
  rules, with the failed run's `request` (so a leftover request stays used) and `retried: true`, which every later
  run of that head keeps: never a second time. After that the Review tap (`consent: false`) is the way on. A current
  unfinished round without a run of its head starts nothing. At start, a run without `endedAt` becomes `stopped`
  unless a live instance's run holds the update lock.
- **Refused bases:** a PR whose polled `base` is not exactly `develop` or `main` (a release), any project, as
  `pr fetch` demands, is `baseRefused`: no check, run or retry (a `cancel` request still runs), only Cancel is
  offered, and `POST` review or merge answers `409 base_refused`. The base's name is never kept.
- **Check before a start:** runs outside the status lock and only for the PR that would start next. A failed check
  (`waiting`: `unreachable`, `timeout` or `login_check_failed`, a failed `gh api user` after ls-remote passed)
  starts nothing and uses neither the ledger, a run entry nor the request; the project is not checked again in
  that poll, the next project's PR is. After a passed check the settings, jobs and status are judged again, and
  only the same PR and head starts. `pick` is set only for a run that started; `waiting` goes away when a check
  passes, the head changes or the PR is no longer due.
- **Claim before a start:** after the check, a review or merge run needs this machine's label on the PR and no earlier
  live tag of another machine; the claim holds 25 minutes and is renewed while the run lasts, and a run whose claim is
  over is killed (`stopped`, judged as any failed run). Without a claim the PR waits (`tagged`, `reviewed_elsewhere`,
  `tag_failed`) under the rules of a failed check, but the project's next due PR can start in that poll. A head that
  another machine reviewed starts only on a request. The label comes off only after the run's process has ended.
  Details: [Review tag](docs/review-tag.md).
- **Token brake:** read from the run's stream-json: `total_cost_usd` and `modelUsage` are cumulative (take the
  last), `rate_limit_event.unifiedWindows.five_hour.utilization` / `seven_day.utilization` with `resetsAt` are the
  plan usage. Stop starting runs when the 5-hour or weekly utilization passes its setting, when PRWatch's own
  rolling 5 h / 7 d cost sum passes its setting, after 3 runs in an hour, or at once on a rate limit until
  `resetsAt`. An auth error (`is_error` with an auth message) pauses every run as "needs login" with no retry
  loop; only a run whose result is `auth` sets "needs login" (a run killed as `timeout`, `output_too_large` or
  `stopped` never does, whatever its stream or stderr said); warn 7 days before `credential_expires_at`.
- **Layout:**
  - `PRWatch.slnx`, `Directory.Build.props` (nullable, implicit usings, code style in build), `.editorconfig`,
    `nuget.config` (RoomKit from GitHub Packages), `roomkit.sha256` (the pinned package's SHA-256), `README.md`.
  - `src/PRWatch/` (the page server): `Program.cs`, `PrWatchApp` (options, route names, wiring), `Page/` (routes, views
    and its end of the connection), the worker's starter (`WorkerStarter`, `WorkerProcess`) and `wwwroot/`
    (`index.html`, `room.js`, `app.js`, `prwatch.css`, icons, manifest).
  - `src/PRWatch.Link/`: `IWorkerLink`, the only way from the page to the worker, its messages and JSON form, and the
    pure code both programs use (list in `docs/worker-link.md`), among it the taps of a PR (`PrActions`, served by
    `GET /api/prs`), the root kinds table (`RootKinds`), the brake's rules (`TokenBrake`), a run's reason (`RunReason`)
    and the verdict on a run (`RunJudge`).
  - `src/PRWatch.Worker/`: `WorkerApp` (the program), `PageConnection`, `WorkerServices`, `WorkerLink`: the watcher,
    the `claude` runner, the check before a start (`RepositoryCheck`) and the git variables (`GitAccess`), the usage
    ledger (`UsageLedger`), the request writer, settings (shared fields plus `roots.<kind>` with `path`, `projects`,
    `reviewerMode`, `autoReviewTrusted`, `autoMergeTrusted`; a file of the old one-root shape is migrated to
    `roots.claude` and saved back) and status (keys `<kind>/<project>-<n>`, `rootErrors` per kind), the judge's part
    that reads files (`RunVerdicts`) and the update lock (`UpdateLock`, shown as `updateLock` in `/api/status`).
  - `tests/PRWatch.Tests/`: xUnit tests with a temporary factory root and fake `job.py` / `claude` scripts.
    `FakeJobPy` writes a `job.py` that prints `poll-output.json` (exit `poll-exit`, pause `poll-sleep`; while `poll-wait` exists it writes
    `poll-started` and blocks until `poll-release`, for at most 60 s (`poll-hold-seconds`), then exits 75 with no output) and logs its
    argv, cwd and environment to a calls file outside the root; `WatcherRig` builds a watcher on its stores and a
    `UsageLedger` (data folder) without a host; `FakeClock` timers fire on `Advance`; `FakeReviewRunner` stands in for the runner
    (`PrWatchFactory.TestServices`; like the real runner it writes the run start to the status), `FakeRepositoryCheck` for the check (the default in
    `PrWatchFactory` and `WatcherRig`), `FakeGit` writes a fake `git` and `gh` (`GitAccessTests` alone runs the real `git`, offline). `FakeClaude`
    writes an executable `python3` fake `claude` in the test's folder that logs argv, cwd and environment, prints
    `stream.jsonl` (`#wait` blocks until a `release` file, `#flood` floods, `#orphan` double-forks a grandchild in
    a new session that keeps stdout and stderr open, writes `orphan-pid` and sleeps until a `release-orphan`
    file), writes `stderr.txt` and exits with `exit-code`; tests supply the environment through the runners'
    test-only `ReadVariable` hook and never write the process environment. The poll timeout is the config value `PollTimeoutSeconds` (default 120; `PollRunner` disposes its kill registrations once the poll has exited, and its test-only `BeforeKill` hook counts the tree kills), the run timeout
    `RunTimeoutSeconds` (default 3600).
  - The runner is `ClaudeReviewRunner` (argv by kind: `ClaudeArgs`, pinned by `ClaudeArgsTests` to
    `prwatch_smoke.py`, and `GameArgs`, pinned by `GameArgsTests`);
    a failure after its process started (before the monitor runs) kills the run with its tree, releases the lock and
    records `run_failed` (test-only hooks `AfterProcessStart` and `StatusStore.BeforeSave`).
  - `scripts/restore.sh` (0755, PRWatch's own): the local restore with the PAT scoped to it (`RestoreScriptTests`);
    after a successful restore it checks `roomkit.<v>.nupkg` against `roomkit.sha256` (no attestation) and on a
    missing or different package removes `roomkit/<v>` from the NuGet packages folder and exits 4.
  - `scripts/launch-agent.sh`, `scripts/updater.sh` (0755): RoomKit's copies of the pinned package; change only
    the block between `# roomkit:app-begin` and `# roomkit:app-end`, PRWatch's own block between `# prwatch:worker-begin`
    and `# prwatch:worker-end` (the same in both) and, in `launch-agent.sh`, the one between
    `# prwatch:paths-begin` and `# prwatch:paths-end` (`ScriptTests` pins the rest of both). Install at login
    with auto-update, from `PRWatch/`: `scripts/launch-agent.sh install --release [--tailnet-host <host>]`. The
    updater ends `busy` while a review run holds `.update.lock`.
  - `.github/workflows/`: CI (`ci.yml`) on every push and PR; its first job, `changes`, runs
    `.github/scripts/ci_changes.py` (the factory's check, copied; Python suite in `.github/scripts/tests/`, run by
    `CiChangesScriptTests`) and skips the macOS and Windows build and tests when only `backlog.md`, `backlog/` or the
    `## Lessons` of a `CLAUDE.md` changed (any doubt runs them). Release (`release.yml`) on a merged
    `release vX.Y.Z` PR into `main` and a prerelease `vX.Y.Z-develop.<run number>` (next patch after the highest
    release) on a push to `develop`, except one that changes only `backlog.md` or `backlog/`.
    The stable update channel ignores prereleases; after a release the `prune` job deletes the prereleases at or
    below it, with their tags. In both (a read-only `verify` job rebuilds the release commit and compares its
    tarball with `.github/scripts/compare-release.py`, `CompareReleaseTests`; once `signing-cert.sha1` is committed, the
    signed files may differ in their signature, which it checks, see `docs/signing.md`; `release` attests only bytes
    whose hash `verify` computed). `linux` and `linux-verify` do the same for the container of the page
    (`container/Dockerfile`, `docs/container.md`, `ContainerTests`), and CI's `container` job builds and starts it.
    Every `dotnet test` step runs with `--blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none`, so a
    hanging test fails the run and the log names it, and every job in both workflows has a `timeout-minutes`.
- **Style:** C# like ControlRoom: file-scoped namespaces, `internal sealed` unless a type must be public, no
  primary constructors, no `var`, braces on every body, camelCase private fields without `_`; 0 warnings. The web
  app is mobile first (iPhone width), works in light and dark mode and shows fixed error texts, never exception
  messages.
- **Git:** `develop` is the working branch: factory work branches off it as `factory/<job-id>` and is merged back with `--no-ff`. `main` holds releases only and is pushed to only for a new release.

## Lessons
- When a check trusts a path, check the type of every component, not just the last: links and special files pass a plain exists check.
- Check a file's type on the opened descriptor (fstat), not on its path before the open.
- In scripts and workflows, capture a command's output and check its exit status before using it: a pipe or an empty result hides a failure.
- Wrap comment and doc lines at the file's usual width before committing.
- Run dotnet test with NUGET_PACKAGES set to the machine's NuGet package folder; without it two ScriptTests fail for the setup, not the code.
- In source-text tests of app.js or CSS, strip whitespace before matching (AssertFlat); never pin line breaks or indentation.
- List every change outside the spec's Scope (such as a CacheVersion bump in room.js) under a 'Beyond the spec' heading in build.md.
- When you move code to another file, search for constants, usings and helpers that nothing uses any more, and delete
  them in the same commit.
- When your change makes a list or count in CLAUDE.md untrue (files PRWatch writes, tests that open a real port), update
  it in the same commit.
- Make sure a new test can fail: check that it goes red without the code it covers.

## Docs
- [Limits panel](docs/limits.md): the panel on the main page, its headline order and the `/api/limits` shape.
- [Updates block](docs/updates.md): the Updates block in Settings, its RoomKit update routes and the
  read-only `/api/update-result` route with its file checks.
- [Status bar](docs/status.md): the status-bar lines of the main page and the `lastPoll` / `rootPolls` /
  `rootErrors` shape of `/api/status`.
- [Repository check](docs/repository-check.md): the check before a run (programs 3 and 4), its waiting codes and
  which outcome gives which code and row text.
- [Review tag](docs/review-tag.md): the label that lets only one machine work on a PR, the claim, its renewals and
  waiting codes, program 6, the earlier rounds of other machines and the known limits.
- [Brake hint](docs/brake-hint.md): the PR row line while the token brake holds a Review, Merge or Cancel tap,
  the `brakeWait` field of `/api/prs` and its texts.
- [Worker link](docs/worker-link.md): the page server and the worker, how the worker starts, connects, stops and
  restarts, the link number and when to raise it, the codes without a worker, the development values, the JSON form and
  the tests of all this.
- [A worker on another machine](docs/remote-worker.md): the switch and the commands, pairing, the key and address
  files, the `/worker` route, `/api/connection`, what stays in memory and what such a page may do.
- [Several machines on one page](docs/several-workers.md): which machine a request means (`?worker=`), turning all off,
  removing a machine, names and the limit of 20, and what the page shows for each.
- [Folder paths](docs/settings-paths.md): the command `paths`, which settings changes a page may make, the settings file's
  lock, its kinds (valid, stale, missing, unusable, linked) and how a running worker takes it up.
- [Face ID](docs/face-id-devices.md): which taps and settings changes need it, what is signed and checked, the known
  limit until #157, registering a device per machine (again), the command `devices`, the code, the page's address, the
  files and the routes.
- [Waiting taps](docs/waiting-taps.md): taps made while the worker is away: what is signed, the order of the worker's
  checks, the files `waiting-taps.json` and `used-taps.json`, when they are sent, the codes and the known limit.
- [Signed requests](docs/signed-requests.md): which taps for the Game Factory are signed or refused, the key file and
  its checks, the expiry after 24 hours and the removal of an expired request file.
- [Signed releases](docs/signing.md): the one-time setup of the certificate, its secrets and `signing-cert.sha1`, what is
  signed and checked, and the check that an update doesn't ask again.
- [Linux container](docs/container.md): the arm64 Linux container of the page in every release: what is in it, how it is
  built twice, compared and started, and how its Linux base is updated.
- [Windows](docs/windows.md): build and start on Windows, what doesn't work there yet, its program folders, variables,
  file checks and process ending, and how a test says that it can't run on a system.
- [Test host](docs/test-host.md): why `PrWatchFactory` turns off config reload and bounds the host build, and the
  load replay command.
- `docs/decisions/README.md`: the index of the decision records (`docs/decisions/NNN-<slug>.md`) that `/factory grill`
  writes; read the records whose item or topic your job touches.
- `docs/glossary.md`: the terms of the project and what each one means.
