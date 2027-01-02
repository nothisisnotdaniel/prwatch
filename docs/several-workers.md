# Several machines on one page

A page server started with `--RemoteWorkers true` serves up to 20 paired machines. Each one runs its own worker, with its
own roots, settings, limits and reviews. Pairing, the key and the connection are in
[A worker on another machine](remote-worker.md); this page is about telling the machines apart.

## Which machine a request means

A machine's `id` is the SHA-256 of its public key's bytes as 64 lower-case hex digits (`KnownWorker.GetId`). `GET
/api/status`, `/api/prs`, `/api/limits` and `/api/settings`, the three taps and `POST /api/settings` take it as
`?worker=<id>` (`WorkerChoice`):

| Paired | Without `?worker=` | With it |
|---|---|---|
| none | `503 worker_not_running` | `404 unknown_worker` |
| one | that machine | that machine, or `404 unknown_worker` |
| several | `400 worker_required`, even when only one is connected | that machine, or `404 unknown_worker` |

An unknown, empty, malformed or repeated `worker` is `404 unknown_worker`, also without `--RemoteWorkers`, where no id
exists. A request with either error reaches no worker, and its body isn't read.

Each machine has its own `RemoteMachine` in `RemoteWorkers`: a connection, the last state and its time. A machine that
breaks off, is slow or connects anew changes nothing for the others; the same key takes only its own old place. While a
machine is away its last state stays, and its Cancel taps and settings changes get `503 worker_not_running` and are not
kept. Its Review, Consent and Merge taps wait for it ([Waiting taps](waiting-taps.md)). None ever goes to another
machine, and removing a machine deletes its waiting taps.

## The connection

`GET /api/connection` keeps its fields, which now describe the paired machine that connected last, and has one more:

| Field | Value |
|---|---|
| `workers` | every paired machine as `{"id","name","connected","lastConnectedAt","hasState"}`, by name (ignoring case), then id |

A machine with another [link number](worker-link.md#the-link-number) is refused before it can prove who it is, so the
page can't name it. It says only which side is too old (`olderWorkerAt`, `olderPageAt`).

## Turn all off, and remove

Both routes exist only with `--RemoteWorkers true` and need the page's token.

- `POST /api/workers/off` takes no body. It sends exactly `{"enabled":false}` to every machine that is connected at that
  moment, to all at once, and answers `{"workers":[{"id","name","result"}]}` for every paired one: `off`,
  `not_connected`, `no_answer` (after at most 10 s) or `failed` (the worker answered with an error). Nothing is sent later
  to a machine that was away. A running review finishes. There is no "all on": each machine is switched on
  with its own switch. On this page that needs Face ID, so a device registered on that machine; before a machine's
  first device, its own local page still switches it on with the token.
- `POST /api/workers/remove` takes `{"worker":"<id>"}` of at most 1024 bytes and answers `{"id":"<id>"}`, or
  `400 invalid_request`, `404 unknown_worker`, `500 not_saved` or `500 workers_unknown`. With an error nothing changed.

`Pairings.Remove` works under the lock of pairing: it saves the list without the key, then ends a running pairing
(`code_ended`), closes the machine's connection and drops its state. A handshake takes its machine's place under the same
lock, so it either sees the new list or is ended with the rest. A tap that was waiting gets `504 worker_no_answer`, and a
late state brings nothing back.

A removed machine isn't told to stop. It is refused with `unknown_key`, logs that text and goes on reviewing until
PRWatch restarts there; then it starts nothing until it is paired again or disconnected. When the last machine is removed,
the next one to pair needs no confirmation.

## Names and the limit

- A new pairing is refused with `name_taken` when another key has the name (ignoring case), at the start and again before
  it is saved. Any device on the tailnet can find out that way that a name is in use. Equal names that are in
  `workers.json` already keep working; the page adds the first 6 digits of the id to each.
- With 20 machines or more in the list a new key is refused with `too_many_workers`. A paired key may pair again, and a
  file with up to 50 machines is still read.
- All 20 can be connected at once. Only 8 connections may wait for their proof, 3 of them from one device
  ([Devices](remote-worker.md#devices)), so after a restart of the page server some get `503 too_many` first and get in
  with their usual retries. The last states take at most 8 MiB each.

## The page

- With one paired machine the main page looks as it does without `--RemoteWorkers`, plus the connection line. With
  several, each has a block with its name, connection line, switch, limits, status, errors and pull requests. A block is
  a region named by its machine, and its headings are one level below that name.
- The page sends the id whenever it knows one. A `/api/connection` without `workers` (an older page server) counts as one
  machine without an id. A page from before this works with one paired machine and gets `worker_required` with several.
- After `worker_required` or `unknown_worker` the page says that nothing was sent and loads the list of machines again.
- The machines load side by side with at most one loading request open for each; a refresh skips a machine whose last load
  still runs. An armed button, a sent tap and an error belong to one machine, also when two show the same pull request.
- Over plain HTTP on the page's own machine a browser opens at most 6 connections at once, so 6 silent machines can hold up
  the others for up to 10 s.
- Settings has a choice of machine, and Save names it. An answer that arrives after the choice changed never fills the
  form. The list of machines with Remove is there too. The answer to a Remove stays until the list gains a machine. With
  several machines the Updates block says that it is for the machine that serves the page.
- "Turn all off" shows only with several machines. It and Remove say what they do and need a second tap within 5 s. The
  warning stays readable after that, with the button unarmed. "All machines are off." goes when a load that started
  after the answer shows a connected machine that is on.
- `connection-line`, `other-version` and `pairing` are `role="status"` regions that are never hidden, because a screen
  reader reads a text only in a region that was there before it. Empty, they take no space. They are written only when the
  text differs. With several machines `connection-line` says how many are connected; the blocks' lines are no live
  regions.
- While the connection line says that there is no data, `home-status` is empty.
- Names and all other text of a machine are set with `textContent` only. A name is shown only when `WorkerName` accepts
  it, and an id is used only as 64 hex digits.

Until #157 whoever has the page's token, or controls the page server, can turn every machine off ([Known limit until
#157](face-id-devices.md#known-limit-until-157)); they can also remove one. A tap and, from a machine's first device on,
a change of its settings need Face ID, and a signature counts for one machine only ([Face
ID](face-id-devices.md#signed-taps)).

## The tests

- `SeveralWorkersTests`: the page server with several workers in memory.
- `SeveralWorkersWebAppTests` (part of `UpdatesWebAppTests`): the served `app.js` in Node with `PageStandIn`, a small
  stand-in for the page, `fetch` and the clock.
