# Worker link

PRWatch is two programs. The page server (`PRWatch`) serves the page and its routes; the worker (`PRWatch.Worker`)
keeps everything that needs the Mac. They meet only at `IWorkerLink`, over one connection that the worker opens. This
page is about both on one machine; [A worker on another machine](remote-worker.md) has what differs there, and
[Several machines on one page](several-workers.md) which worker a request means.

## The two programs

- **Page server** (`src/PRWatch/`): RoomKit's wiring and `Page/`: `PageRoutes` (routes, body caps, HTTP codes,
  headers), `PrsView` (`GET /api/prs`), `SettingsView` (`GET /api/settings` and a saved change), `WorkerRoute`
  (`GET /api/worker`) and `WorkerConnection`, its end of the connection and its `IWorkerLink`. `GET /api/limits` is
  built here, at the page's clock. `GET /api/update-result` stays here too: `UpdateInfo` only reads the updater's two
  files. `WorkerStarter` and `WorkerProcess` keep one worker running.
- **Worker** (`src/PRWatch.Worker/`, `WorkerApp`): a generic host without Kestrel that listens on nothing.
  `WorkerServices` registers the stores, the ledger, the update lock, the watcher, the runners, the repository check,
  the request writer and `WorkerLink`, the real `IWorkerLink`. `PageConnection` is its end of the connection.
- **Shared, pure code** (`src/PRWatch.Link/`): the link itself, the records of `Status.cs` and `Settings.cs`,
  `PrWatchJson`, `PrRules` (with `IsRequestUsed`), `PrActions`, `RootKinds`, `TokenBrake`, `LedgerEntry`, `Limits`,
  `LockHolder`, `RunReason`, `PrRequest`, `PasskeyRules`, `RunJudge` (its part that reads files is the worker's
  `RunVerdicts`), and what both programs need to start: `DataPaths`, `ChildEnvironment` and `DevOptions`. For a worker
  on another machine also its messages and rules (`RemoteMessages.cs`, `RemoteRules.cs`) and `PrivateFolder`, which
  reads and writes files.

`dotnet publish src/PRWatch` puts both programs into one folder through a plain `ProjectReference`, so the install
script, the updater and the release package carry both. The updater swaps that folder as a whole. On two machines each
one updates by itself, so the versions can differ: what must fit is [the link number](#the-link-number).

## Start and stop

- The page server starts the worker beside it once it listens: `PRWatch.Worker`, or `dotnet PRWatch.Worker.dll` when it
  runs under `dotnet` itself. Its arguments are only `--TokenFile`, `--FactoryRoot`, `--PollTimeoutSeconds`,
  `--RunTimeoutSeconds`, `--Port` and `--ToolPath`, each only when the page server has it. Its environment is only
  `HOME`, `USER`, `TMPDIR` and `PATH` (= `FIXED_PATH`). `--FactoryRoot` stays on the page server's command line, because
  the install script puts it there; only `WorkerProcess` reads it, to hand it on.
- The worker first becomes the leader of its own process group, then connects, and only then polls. A worker that the
  page server refuses does nothing.
- After the worker exits, for whatever reason, the page server kills what is left of its process group (a running
  `claude` too) and only then starts a new one, so two review runs never overlap. It waits 1 s, then 2, 4 ... up to
  60 s, and 1 s again after a worker that was connected for 60 s. The new worker shows the old run as `stopped` and
  releases its update lock.
- The page server holds the worker's stdin open. When the page server stops, it ends that stdin and kills the group
  after 8 s, so the worker is gone within 10 s, below launchd's 20 s. When the page server is killed, stdin ends by
  itself: the worker stops the run and exits.

On Windows the two programs are `.exe` files, the variables are others and job objects stand in for the process group
([Windows](windows.md)). The worker's state says `reviewsUnavailable`, so the page turns reviews and actions off, and
`GET /api/connection` says `windows`, for the page's other texts. A tap gets `not_on_windows`.

## The connection

One WebSocket from the worker to `GET /api/worker` on `127.0.0.1:<port>`. The worker reads the access token from its
file at each connect and sends it only in the `Authorization` header, with its link number in `PRWatch-Link`. It tries
again 1 s after the connection ended or was refused.

| Answer | When |
|---|---|
| 401 | no token or a wrong one (RoomKit) |
| 421 `bad_host` | a `Host` that RoomKit doesn't know |
| 403 `forbidden` | any `Origin` (a browser), or a `Host` other than `127.0.0.1:<port>`, so also through `tailscale serve` |
| 400 `no_websocket` | a plain request |
| 400 `bad_number` | a `PRWatch-Link` that is no valid number, or that is sent twice |
| 409 `other_number` | a worker with another link number or with none |
| 409 `worker_connected` | a second worker |

Every 409 has the page server's own number in `PRWatch-Link`.

Each message is one `LinkJson` text of at most 8 MiB: a `LinkCall` with its number from the page server, a `LinkAnswer`
with the same number from the worker. A larger or unreadable message, or an answer that doesn't fit its call, closes the
connection.

## The link number

`LinkProtocol.Number` is the number of the way the two programs talk. They connect only when both have the same one,
whatever their versions. The worker sends it in the header `PRWatch-Link` on both routes, and the page server compares
it before the WebSocket opens (`LinkGate`). Only 1 to 9 digits without a leading zero are valid (`LinkNumber`).

- **Different numbers:** no call, tap, setting or state passes. The lower number is the side to update, and both sides
  say which one that is: the page in a line, the worker in its log, and `connect` and `confirm` in the terminal.
- **No number:** a worker without the header is older than the number, and so is a page server whose 409 has none. A
  program from before the number still says "Update both", because it knows no better.
- **On the page:** `GET /api/connection` has `olderWorkerAt` and `olderPageAt`, each the time of the last such refusal
  for 2 minutes after it, else `null`. Both can be set. They are in memory only.
- **During the pause:** a worker that starts then polls and reviews nothing until the page server fits; one that was
  accepted before goes on. It keeps trying as after any refusal and needs no restart. A Review, Consent or Merge tap
  waits for up to 24 hours ([Waiting taps](waiting-taps.md)). After a restart of the page server only the taps that were
  saved before it wait: what a new tap needs is in memory only, so none can be made until the worker has connected
  once.
- **It is no secret and proves nothing.** Every other check stays. A worker on another machine also signs its number, so
  one that was changed on the way fails the proof. The refusal comes before that proof, so any device in the tailnet can
  make the page show a line, and the page can't name the machine.

The first release with the number pauses the link once, until both sides have it.

**When to raise it:** with every change of what the two programs send each other: a message, a body, a signed text, a
route, a list of codes or a size. `LinkContractTests` writes all of that as one text and compares it with
`tests/PRWatch.Tests/Fixtures/link-contract-<number>.txt`. When it fails, raise `LinkProtocol.Number` by 1 and add the
file of the new number; the failure says where its text is. Never change the file of a number that was released: a
review rejects that. The test can't see a change of meaning, for example another unit in the same field, so raise the
number for that too.

The page server's number comes from the `LinkGate` service, and the worker's from a property of `PageConnection` and
`RemoteCommands`. Only tests set another one, never the command line, the environment, a file or a request.

Decision record 022 (link number) has the reasons.

## The calls

| Call | In | Out |
|------|----|-----|
| `GetStateAsync` | nothing | `WorkerState`: `Status` (its `updateLock` read at the call), `Settings`, the ledger's entries and one `FactoryInfo` per root kind |
| `SubmitRequestAsync` | `RequestCommand`: the action and the body's bytes | `RequestAnswer`: the accepted request, or a code of `RequestErrors` |
| `ChangeSettingsAsync` | `SettingsCommand`: the body's bytes, and whether "Turn all off" sent it | `SettingsAnswer`: the saved settings and root infos, or a code of `SettingsErrors`, `invalid_settings` with the invalid fields |
| `RegisterDeviceAsync` | `DeviceCommand`: `start`, `register` with the body's bytes, or `tap` | `DeviceAnswer`: the challenge, when the waiting request ends, a tap's challenge, or a code of `DeviceErrors` |

- A command carries the bytes as the client sent them. The page only caps their size (4096 bytes for a tap, 16 KiB
  for the settings, 8 KiB for a passkey); the worker makes every check itself, the caps too.
- One request command is one worker call: check the Face ID signature when the tap needs or has one, read the signing key
  when the tap needs one and refuse it if it must be, write the request file, `Watcher.NoteRequest`, the status with the
  tap, then `PollSoon`, in this order. The file and the tap share one clock read. One settings
  command checks the signature when the change needs or has one, saves the change and resets the login state.
- `PageConnection` hands a tap or a settings change to the worker with where it came from (`ITapLink`, `TapOrigin`): the
  page server on this machine, or a remote one. It takes that from the connection that carried the call, never from the
  message. One handed over without it counts as remote. [Face ID](face-id-devices.md#signed-taps) says what depends on it
  for a tap, [Folder paths](settings-paths.md) and [Signed settings](face-id-devices.md#signed-settings) for a settings
  change.
- The HTTP code of an error code is the page's: `invalid_request` 400, `root_not_ready`, `stale_request`,
  `base_refused`, `key_not_private`, `key_invalid` and the [codes of Face ID](face-id-devices.md#how-a-tap-is-signed)
  409, `unknown_pr` 404, `write_failed` 500;
  `invalid_settings` 400, `paths_only_on_machine`, `remote_settings` and the codes of Face ID 409, `save_failed` 500.
- [Face ID](face-id-devices.md) has the codes of a registration. No call trusts or removes a device.

## Without a worker or an answer

- `503 {"error":"worker_not_running"}`: no worker is connected, or a question for the state got no answer. It is the
  answer of `GET /api/status`, `/api/prs`, `/api/limits` and `/api/settings`, of the three taps and of a settings
  change. Nothing was sent and nothing is kept for later, except a Review, Consent or Merge tap that the page sends as a
  [waiting tap](waiting-taps.md).
- `504 {"error":"worker_no_answer"}`: a tap or a settings change was sent, and the connection ended or 10 s passed
  without an answer. The worker may have carried it out, so the page server never sends it again.
- The page, `/health`, the update routes and the push routes need no worker.

The web app shows a fixed text for each code. Rows that are already shown stay, and the next good refresh clears the
text on the main page.

## Development values

`--Port <1-65535>` (both programs) and `--ToolPath <absolute folder>` (where the worker looks for `git` and `gh` first)
let `TwoProgramsTests` run the real programs. `DevOptions` accepts them only in a build of the version `dev`; a release
prints a fixed text and exits 2 before it listens, connects or starts anything, and so does a `dev` build given a bad
value. They are read from the program's own command line only, never from the environment, a config file or a request.
The install script passes neither, so an install from source keeps port 8101 and `FIXED_PATH`. `python3` and the `PATH`
of every child stay on `FIXED_PATH` in any case.

## The JSON form

`LinkJson` is the one JSON form of all of it.

- Times keep every tick. `PrWatchJson`, the form of the API and of the files, cuts them to milliseconds.
- Every map keeps its keys in their order and compares them ordinally. A sorted map needs its own line in
  `LinkJson` for its value type: without it the serializer sorts the keys by culture.
- Reading is strict: an unknown or repeated property, a missing required one and a null where none belongs fail.

`WorkerLinkTests` round-trips every type with no property left at its default. A new property fails that test until
`LinkSamples` fills it.

## The tests

- `PageBoundaryTests` follows the compiled code (`CodeWalk`) from every type in `PRWatch.Page` and `PRWatch.Link`
  through calls, lambdas, async bodies, static constructors and interface calls. It fails on a worker type, a process, a
  file or folder, native code and any RoomKit type but `RoomRoutes`. It stops at `IWorkerLink`. The two exceptions are
  `UpdateInfo` with `PrivateFileReader`, and `KnownWorkersFile` with `PrivateFolder`. It does not see code that is reached
  only by reflection. A new worker class goes into its `WorkerTypes` list.
- `PageOnlyTests` hosts the page with a stand-in worker, no factory folder and none of the worker's services.
  `PrWatchFactory` runs the worker's services in the page's host, and never starts a worker.
- `LinkNumberTests` (both sides with different numbers, on both routes) and `LinkContractTests` (the text of each
  number). `LinkTries` gives a test the page server's whole refusal.
- `WorkerConnectionTests` (both ends of the connection, in memory), `WorkerStarterTests` (waits and stop, with a fake
  worker and clock), `WorkerProcessTests` (arguments and environment) and `DevOptionsTests`.
- `TwoProgramsTests` starts both real programs with stand-in tools. It,
  `WindowsTwoProgramsTests` (the same on Windows, with real python and `git --version`), `RemoteWorkerHttpsTests` and
  the listener with a fixed answer in `LinkNumberTests` are the only tests that open a port: a free one on `127.0.0.1`.
