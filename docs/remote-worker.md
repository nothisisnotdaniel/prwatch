# A worker on another machine

The page server and its worker can run on two machines. The worker connects out to the page server at an HTTPS address
that its user set, after the two were paired once by a matching code. Without an address, and without the switch below,
everything works as in [Worker link](worker-link.md). Several machines can be paired with one page:
[Several machines on one page](several-workers.md).

**Every tap through a remote page server needs Face ID.** The worker checks its signature itself against the devices it
trusts, so whoever controls the page server can't review, consent, merge or cancel anything alone. Until a device is
registered on the worker's machine, it refuses every tap, and the page says how to register one
([Face ID](face-id-devices.md#signed-taps)). A signed Merge or Consent for a `game` PR is then signed with the Game
Factory's key as a local one is ([Signed requests](signed-requests.md)).

The settings change through a remote page server with Face ID too ([Signed
settings](face-id-devices.md#signed-settings)). Until a device is registered on the worker's machine, such a page can
only switch PRWatch off; every other change gets `409 remote_settings`. "Turn all off" needs only the page's token until
#157, so a tampered page server can switch the machine off, but change nothing else ([Known limit until
#157](face-id-devices.md#known-limit-until-157)). The folder paths and the `claude` program change only with a command
on that machine ([Folder paths](settings-paths.md)). A device for Face ID, too, is trusted or removed only by a command
there ([Face ID](face-id-devices.md)). A connected machine uses the address in `page-address.json` for Face ID too, and
`devices address <address>` is refused there.

## Set it up

1. On the machine with the page: start `PRWatch` with `--RemoteWorkers true --TailnetHost <host>`, reached over HTTPS
   through `tailscale serve`. It then starts no worker of its own. Only the command line counts, never the environment or
   a config file. Another value than `true` or `false`, or no `--TailnetHost`, prints a fixed text and exits 2.
2. On the worker's machine: `PRWatch.Worker connect https://<host>[:<port>] [--name <name>]`. It shows a name and a code
   of 8 digits; the page shows the same two, up to 30 s later, because it refreshes every 30 s. Answer `y` only if both
   are the same. Without `--name` the name is the machine's.
3. If a worker is paired already, also run `PRWatch.Worker confirm` on a machine that is. It shows the waiting name and
   code and asks for a `y` too.

`PRWatch.Worker` is not on the `PATH`: it is in PRWatch's app folder, beside the page server (after an install on a Mac,
`~/Library/Application Support/PRWatch/server`). Run it there as `./PRWatch.Worker <command>`.

`PRWatch.Worker disconnect` removes the address: the worker goes back to the page server on its own machine. The key
stays, and the page server still knows it. Each command takes `--TokenFile`, as the worker does; its folder is the data
folder. A running worker follows a set, changed or removed address within 10 s.

**The first pairing:** while no worker is known, any machine that reaches the page server can pair first. The page then
shows a name and a code that aren't yours. Do nothing with them: the check is that both ends show the same.

While the worker is connected elsewhere, the page on its own machine says that the review worker isn't running.

## The address and the key

- An address is exactly `https://<host>` or `https://<host>:<port>`: no user, path, query or fragment. The connection
  uses .NET's own check of the certificate and its name, no proxy, no redirect and no cookie, and never carries the
  page's access token (`RemoteDial`).
- `page-address.json` (address and name) and `worker-key.pem` (an ECDSA P-256 key made at the first `connect`) are in the
  worker's data folder, mode `0600` (`RemoteFiles`). They are read only when the folder is a real one of the user with mode
  `0700` and the file is a plain one of the user with mode `0600`, checked on the opened descriptors (`PrivateFolder`).
  The private key never leaves the machine.
- The worker uses the page server on its own machine only when there is truly no entry `page-address.json`, whatever the
  folder is. An entry that can't be used means no connection at all, never a fall back.
- With an address the worker waits 1 s after a failed try, then twice as long each time up to 30 s, and 1 s again once it
  was accepted. It polls only after its page server accepted it once; in later breaks the reviews go on.

## The connection

One WebSocket at `GET /worker`, outside `/api/`, because RoomKit asks for the page's token there and a worker on another
machine must not have it. The route exists only with the switch; `/api/worker` is then gone.

| Answer | When |
|---|---|
| 421 `bad_host` | a `Host` that RoomKit doesn't know |
| 403 `forbidden` | any `Origin` (a browser), or a `Host` other than the tailnet name with its port |
| 400 `no_websocket` | a plain request |
| 400 `bad_number` | a link number that isn't valid |
| 409 `other_number` | a worker with another [link number](worker-link.md#the-link-number) or with none |
| 503 `too_many` | 8 connections wait for their proof or their pairing already, or 3 of [the same device](#devices) |

1. The page server sends 32 random bytes (`RemoteChallenge`).
2. The worker answers within 10 s with a purpose, its public key, its name and a signature (`RemoteProof`). It signs a
   fixed context, the purpose, the address's host and port, those bytes, its public key, its name and its link number
   (`RemoteKeys.Text`), so a signature counts for nothing else.
3. The page server says what follows (`RemoteNews`), by the purpose:
   - `work`: a known key is accepted, and the calls of [Worker link](worker-link.md) follow. Every
     paired worker can be connected at the same time; the same key takes the place of its own old connection only.
   - `pair`: a code, and the user's answer to it (`RemoteReply`).
   - `confirm`: the waiting name and code, for a known key only, and that user's answer. Neither takes the worker's place.

Messages up to there have at most 4 KiB. Both ends ping every 15 s and give up 15 s later. The worker prints a name or a
code only in its exact form; anything else ends the command.

A connect that is refused by its status gets a fixed text too: 404 (no `--RemoteWorkers true`), 403 and 421 (not the
tailnet name), 409 with another link number (which side to update) and 503 (busy). A running worker logs that text, or
the refusal's, once for each reason.

One pairing runs at a time (`pairing_busy`). Its code works once. It runs out (`code_expired`) after 3 minutes without
the waiting worker's answer, and 10 minutes after its start in any case. It also ends with an `n`, an answer with
another code, a message after the answer, or the end of its connection. An answer names the code it was given for, so a
late one can't count for the next pairing. A machine that is paired already may pair again, for a new name, without
`confirm`. A name that another machine has is refused (`name_taken`), and so is a new machine while 20 are paired
(`too_many_workers`).

After that, the [device](#devices) that started the pairing may have to wait before it starts the next one; meanwhile it
gets `pairing_busy`, and every other device can pair at once:

| The pairing ended | The device waits |
|---|---|
| its code ran out (3 or 10 minutes), or a paired machine answered `n` in `confirm` | 1 hour |
| by the device itself (an own cancel): an `n`, an answer with another code, a message after its answer, or the end of its connection, a dropped one too | 1 minute for the first, then longer (below) |
| paired, by a removed machine, or because of the list (`workers_unknown`, `not_saved`, or `name_taken`, `too_many_workers` and `code_ended` when the list changed meanwhile) | no wait |

A refusal before the start (`name_taken`, `too_many_workers`) starts no pairing and makes nobody wait. An own end at or
after the deadline, before the page server's timer ran, counts as a code that ran out (1 hour), not as an own cancel.

Own cancels are counted per device, and each one waits longer:

| Own cancel | The device waits |
|---|---|
| 1st | 1 minute |
| 2nd | 1 hour |
| 3rd, 4th, 5th, 6th | 2, 4, 8, 16 hours |
| 7th and every later one | 24 hours |

A wait that ends keeps the count. The count is forgotten 7 days after the device's last own cancel, or when that device
pairs successfully; then the next own cancel waits 1 minute again. A run-out and a paired machine's `n` wait their hour
and don't change the count, and a new wait never shortens a longer one. The worker can't tell how long its machine must
wait (the messages carry no wait), so its texts name the range: `code_expired` says 1 hour, `code_ended` and the new
machine's own `n` say 1 minute at the earliest and up to 24 hours.

The waits and the counts are kept in memory only, each for at most 256 devices (past that, waits that are over and
forgotten counts go first, then the wait that ends soonest and the count whose last own cancel is oldest), so a restart
of the page server clears them.

### Devices

The page server tells devices apart by the address that `tailscale serve` writes into `X-Forwarded-For`
(`RemoteSource`): the last comma-separated entry of the last such field, trimmed, when it is an IP address in its normal
written form (an IPv4-mapped IPv6 address counts as its IPv4 one). The last entry is taken so that an address a device
sends along doesn't count, whether Tailscale replaces the field or appends to it. Anything else, a missing header
included, is one shared "no address" device. The connection's own address is never used: behind `tailscale serve` it is
always loopback. Each device holds at most 3 of the 8 places for connections that aren't accepted yet, so one device
can't stop a paired worker elsewhere from reconnecting; an accepted connection frees its place. No address is logged.

Known limits: the header counts only because the page server listens on loopback behind `tailscale serve`; any program
on the page server's machine can send any address in it, and with 256 made-up addresses it can also push a real
device's wait or count out of the lists. Several hostile devices together can still fill the 8 places or take turns at
the one pairing. The very first pairing, while no worker is known, is open to any device (#163).

## What the page server keeps

- `workers.json` in its data folder: the names and public keys of paired workers, nothing else (`KnownWorkersFile`, the
  same file rules as above). Only a file that truly isn't there means that none is known. One that can't be read or
  isn't valid means that the workers are unknown, and everything is refused (`workers_unknown`).
- `waiting-taps.json` in its data folder: the taps for a worker that is away ([Waiting taps](waiting-taps.md)).
- In memory only: the pairing, the [waits and own-cancel counts](#the-connection) of devices and each worker's last
  state, which it asks for on connect and every 60 s. No state or code is written to disk, and no state, tap or code
  is logged. After a restart there is no data but the waiting taps until a worker connects.

## The page

`GET /api/connection` (with the page's token) is `{"remote":false,"olderWorkerAt":null,"olderPageAt":null}` without the
switch, with the last two as below, else:

| Field | Value |
|---|---|
| `connected`, `name` | of the paired worker that connected last: whether it is connected, and its name |
| `lastConnectedAt` | the end of its last connection; `null` while connected |
| `hasState` | whether there is a state of it to show |
| `pairing` | `{"name","code","needsConfirm"}` while a pairing runs, else `null` |
| `workers` | every paired worker ([Several machines](several-workers.md)) |
| `olderWorkerAt`, `olderPageAt` | a refused [other link number](worker-link.md#the-link-number), by the side that is too old |

While a worker is away the page shows its last state with that time. A Review, Consent or Merge tap then waits for the
worker ([Waiting taps](waiting-taps.md)); a Cancel tap and a settings change get `503 worker_not_running`.

## The tests

- `RemoteWorkerTests`: the page server's end in memory, with a fake clock and fixed codes. `SeveralWorkersTests`: the
  same with several workers.
- `RemoteFilesTests`, `RemoteWorkerEndTests`: the worker's files, waits and commands.
- `RemoteWorkerHttpsTests`: the real page server program on a free port of `127.0.0.1` behind a TLS stand-in
  (`TlsFront`) with the test's own certificate authority. `TwoProgramsTests` checks the real worker with a set address.
