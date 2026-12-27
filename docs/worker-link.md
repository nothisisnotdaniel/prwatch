# Worker link

PRWatch is one program with two sides. The page side serves the routes; the worker side keeps everything that needs
the Mac. They meet only at `IWorkerLink`, so that they can become two programs (item 117) without another change
to either side.

## The two sides

- **Page** (`src/PRWatch/Page/`): `PageRoutes` (routes, body caps, HTTP codes, headers), `PrsView` (`GET /api/prs`),
  `SettingsView` (`GET /api/settings` and a saved change). Its only services are `IWorkerLink` and `TimeProvider`.
  `GET /api/limits` is built here, at the page's clock. `GET /api/update-result` stays here too: `UpdateInfo` only
  reads the updater's two files.
- **Worker** (registered by `WorkerServices`): the stores, the ledger, the update lock, the watcher, the runners, the
  repository check, the request writer and `WorkerLink`, the real `IWorkerLink`.
- **Shared, pure code** either side may use: the records of `Status.cs` and `Settings.cs`, `PrWatchJson`, `PrRules`
  (with `IsRequestUsed`), `PrActions`, `RootKinds`, `TokenBrake`, `Limits`, `LockHolder` and the pure part of
  `RunJudge`.

`PrWatchApp` holds the options, the data folder, the route names and the wiring of both sides.

## The link (`src/PRWatch/Link/`)

| Call | In | Out |
|------|----|-----|
| `GetStateAsync` | nothing | `WorkerState`: `Status` (its `updateLock` read at the call), `Settings`, the ledger's entries and one `FactoryInfo` per root kind |
| `SubmitRequestAsync` | `RequestCommand`: the action and the body's bytes | `RequestAnswer`: the accepted request, or a code of `RequestErrors` |
| `ChangeSettingsAsync` | `SettingsCommand`: the body's bytes | `SettingsAnswer`: the saved settings and root infos, or a code of `SettingsErrors` with the invalid fields |

- A command carries the bytes as the client sent them. The page only caps their size (1024 bytes for a tap, 16 KiB
  for the settings); the worker makes every check itself, the caps too.
- One request command is one worker call: write the request file, `Watcher.NoteRequest`, the status with the tap, then
  `PollSoon`, in this order. One settings command saves the change and resets the login state.
- The HTTP code of an error code is the page's: `invalid_request` 400, `root_not_ready`, `stale_request` and
  `base_refused` 409, `unknown_pr` 404, `write_failed` 500; `invalid_settings` 400, `save_failed` 500.

## The JSON form

`LinkJson` is the one JSON form of all of it. Nothing sends it yet: the link is a plain call today.

- Times keep every tick. `PrWatchJson`, the form of the API and of the files, cuts them to milliseconds.
- Every map keeps its keys in their order and compares them ordinally. A sorted map needs its own line in
  `LinkJson` for its value type: without it the serializer sorts the keys by culture.
- Reading is strict: an unknown or repeated property, a missing required one and a null where none belongs fail.

`WorkerLinkTests` round-trips every type with no property left at its default. A new property fails that test until
`LinkSamples` fills it.

## The boundary test

`PageBoundaryTests` follows the compiled code (`CodeWalk`) from every type in `PRWatch.Page` and `PRWatch.Link`
through calls, lambdas, async bodies, static constructors and interface calls. It fails on a worker type, a process, a
file or folder, native code and any RoomKit type but `RoomRoutes`. It stops at `IWorkerLink`. The one exception is
`UpdateInfo` with `PrivateFileReader`. It does not see code that is reached only by reflection.

A new worker class goes into its `WorkerTypes` list. `PageOnlyTests` hosts the page with a stand-in worker, no factory
folder and none of the worker's services.
