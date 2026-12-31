# Face ID for taps and settings, and its devices

A device is registered on each machine separately: the page makes a passkey, and a command on the machine trusts it.
From then on each Merge, Consent, Review and Cancel of that machine is confirmed with Face ID or Touch ID, and so is
each change of its settings, switching it on or off included. The machine's worker checks both
([Signed taps](#signed-taps), [Signed settings](#signed-settings)). "Turn all off" doesn't ask for it yet
([Known limit until #157](#known-limit-until-157)).

**Register a device only on a page server you trust.** The code protects against a mix-up and against somebody else who
registers at the same time, not against a tampered page server. Such a server also serves the page itself, so it could
register another device and still show you the code that the machine expects.

## Register a device

1. Once per machine, tell it the page's Tailscale address ([The address](#the-address)), with your own in the place of
   the example, and answer `y`:

```
scripts/launch-agent.sh devices address https://mac.example.ts.net:8443
```

2. Open the page at its Tailscale address in Safari, then Settings, "Face ID". The page at `127.0.0.1` has no button
   and names the address to open.
3. Tap Register, give the device a name (1 to 40 letters, digits, spaces, dots, underscores or dashes), tap
   Continue with Face ID and confirm.
4. Run the command on the machine, compare the code and answer `y` only if it is the same:

```
scripts/launch-agent.sh devices confirm
```

All of it must be done within 5 minutes from the tap on Register. Then start again.

| Command | What it does |
|---|---|
| `scripts/launch-agent.sh devices` | lists the devices with the date and the address each was registered for |
| `scripts/launch-agent.sh devices confirm` | shows the waiting device's name, address and code, then asks `[y/N]` |
| `scripts/launch-agent.sh devices remove <name>` | removes a device; quote a name with spaces |
| `scripts/launch-agent.sh devices address` | shows the address and which file it comes from, or how to set one |
| `scripts/launch-agent.sh devices address <address>` | shows the old and the new address, asks `[y/N]`, then sets it |
| `scripts/launch-agent.sh devices address none` | the same, but removes the address |

Without the script run `PRWatch.Worker devices …` in the app folder; it also takes `--TokenFile`, whose folder is the
data folder. The command needs no running worker and opens no connection. An installed version from before this command
doesn't know it: update PRWatch first.

| Exit code | When |
|---|---|
| 0 | listed, shown, saved, removed, or an address that is already so |
| 1 | no `y`, nothing waiting, an unknown name, a list or address that can't be read, a failed lock or save, an address while `page-address.json` exists, or Windows |
| 2 | an unknown, repeated or missing word or option, or an address of another form |

- The passkey is synced through iCloud, so it works on all your Apple devices
  ([record 013](decisions/013-allow-synced-passkeys.md)).
- With several machines, register on each one. Each registration makes its own passkey, named after the machine.
- A passkey belongs to a host name. After a new host name or port, set the new address and register again; the
  old entry stays in the list until you remove it.
- A declined, expired or removed passkey stays in the iPhone's Passwords app until you delete it there. The machine
  can't delete it.
- On Windows it doesn't work yet; the command and the page say so and nothing is changed.

## Signed taps

**When a tap needs Face ID**

| The page server | A tap needs Face ID |
|---|---|
| on another machine than the worker | always, for every root; until a device is registered no tap is accepted |
| on the worker's machine | from the first registered device on, and then for good; before it, the page's token is enough |

Automatic reviews, their retry and automatic merges never need it.

- **After the first registration open the Mac's own page at its Tailscale address too.** Passkeys don't work at
  `127.0.0.1`, so that page can't tap, change settings or switch off any more; it names the address to open.
- There is no way back to the token alone. Whoever gives up Tailscale after registering a device can't tap at all.
- With Face ID the first tap is enough: the prompt stands in for "Tap again". While it is open no other tap and no
  settings change starts.

**Known limit:** the prompt doesn't show what is signed. A tampered page could show one pull request and have another
one signed; it could also use up challenges and so block taps, but not approve any.

### Register again

Both ways are the registration above; there is no other one, and no page and no message shortens it.

- **After the last device was removed:** tap Register on the page, then run
  `scripts/launch-agent.sh devices confirm` on the machine.
- **When `devices.json` can't be used:** correct or delete the file by hand on the machine. If you deleted it, tap
  Register and run `scripts/launch-agent.sh devices confirm`, as above.

Until then every tap and every settings change is refused. The marker `face-id-required.json` keeps it so after
`devices.json` was deleted.

### How a tap is signed

1. The page asks for a challenge with `POST /api/prs/challenge`. The answer has 32 random bytes, the page's address, the
   GUID in the machine's `machine-id` and the credential IDs registered for the current address. The worker keeps up to
   64 open challenges in memory, each for 5 minutes; a restart ends them all.
2. The device signs the SHA-256 of these lines, joined by a line feed: `PRWatch tap 1`, the action (`merge`, `consent`,
   `review` or `cancel`), the GUID, the root, the project, the number, the full commit and the challenge. The page takes
   them from the tapped row (`tapHash` in `app.js`), the worker from the request it is about to carry out
   (`PasskeyRules.TapHash`). A test on each side holds both to the same fixed value.
3. The tap's body carries `faceId`: `challenge`, `credentialId`, `authenticatorData`, `clientDataJson` and `signature`,
   all base64url. The worker checks it before it looks at the pull request, reads the signing key or writes anything
   (`TapChecks`). A `faceId` that is sent is always checked, needed or not.

The check uses the challenge up first, whatever the outcome, so a signature counts once. Then all of this must hold: the
challenge is less than 5 minutes old; the device is in `devices.json` at this moment, for the address that counts now;
the type is `webauthn.get`, the origin is exactly the address and there is no `crossOrigin`; the host's hash, user
present and user verified are in the authenticator's data; and the device's key verifies the signature.

A tap that is made while the worker is away has no challenge and signs other lines ([Waiting taps](waiting-taps.md)).

A refused tap starts nothing and writes no request file. Only a waiting tap that is refused after this check leaves
something: its `id` in `used-taps.json`. The first code that fits is the answer, a 409; the page has a fixed text for
each:

| Code | When |
|---|---|
| `devices_unreadable` | `devices.json` can't be used |
| `no_address` | the machine has no address for the page |
| `face_id_no_device` | no device is registered for the current address |
| `machine_id_unusable` | `machine-id` can't be used or made |
| `face_id_required` | the tap has no signature |
| `face_id_expired` | the challenge is unknown, used or too old |
| `face_id_refused` | anything else is wrong |

The challenge route gives the first four too. `GET /api/prs` says with `faceId` whether this machine's taps need it, and
with `settingsFaceId` whether its settings do.

## Signed settings

**When a settings change needs Face ID:** from the machine's first registered device on, on every page and then for
good. That covers Save and a machine's own switch, on and off. Before the first device everything works with the page's
token: the page on the worker's machine may change everything but the paths, a page server elsewhere may only switch
PRWatch off. On Windows Face ID doesn't work yet, so nothing is signed there and the page shows no list of changes.

There is no command for emergencies. To stop PRWatch without Face ID, stop the program on the machine.

**The list above Save.** The prompt itself can't show what you change, so the page lists it above Save: each changed
field with its old and its new value, for example "Poll every (minutes): 5 → 10". The list and the change that is sent
come from the same comparison (`changedFields` in `app.js`). A number field without a number isn't listed; Save marks
it. If a setting was changed elsewhere meanwhile, the last save wins.

**How a change is signed.** The challenge is the one of a tap (`POST /api/prs/challenge`). The device signs the SHA-256
of these lines, joined by a line feed: `PRWatch settings 1`, the machine's GUID, the SHA-256 of the change's JSON text
(64 lowercase hex digits) and the challenge (`settingsHash` in `app.js`, `PasskeyRules.SettingsHash` in the worker; one
test on each side holds both to the same fixed value). The first line differs from a tap's, so a signature never fits
the other kind.

`POST /api/settings` then has exactly two keys:

```
{"change": "{\"pollMinutes\":10}", "faceId": {…}}
```

`change` is the very text that was signed, as a string. The worker hashes, reads and applies that text and nothing else
beside it. `faceId` has the five values of a tap and goes through the same checks. A sent signature is always checked,
needed or not. The folder paths and the `claude` program stay with the command also when the change is signed
([Folder paths](settings-paths.md)).

A refused change leaves the file, the settings in memory and the login state as they were. The codes are those of a tap
([above](#how-a-tap-is-signed)), all 409, with the page's own texts. A body with a `faceId` but of another form gets
`400 invalid_settings`.

### Known limit until #157

**"Turn all off" needs only the page's token.** Whoever has the token, or controls the page server, can switch a machine
off with it (`POST /api/workers/off`), also one that has a device. The page server marks that switch-off for the worker
(`SettingsCommand.AllOff`), but the mark is only the page server's word and protects nothing: the worker can't check it.
It takes the mark only from a page server elsewhere and only for exactly `{"enabled":false}`, so nothing else can be
changed that way. Switching on and every other change need Face ID, and on the machine's own page switching off too.

## The address

Only a command on the machine sets the address that a passkey must be made for. No page, message or start argument does.

- **Find it:** `tailscale serve status`, on the machine with the page, shows the address that leads to PRWatch. It is
  also what you type in Safari.
- **Form:** `https://<machine>.<tailnet>.ts.net`, and nothing after it but the port. The port is needed when it isn't
  443: `https://mac.example.ts.net:8443`. Another kind of host is refused.
- **Change or remove it:** run `devices address` with the new address, or with `none`. A running worker follows at its
  next call. A change means registering again: devices of another address stay in the list, marked "must be registered
  again", but don't count. They count again when their address is set again. A registration that waits ends.
- A wrong address trusts nothing: the page then names that address and shows no button.

Without an address nothing can be registered (`no_address`); the page and `devices` then name the command. The page
never fills in its own address, because the machine must not take it from there.

**A machine connected to a page server elsewhere** has an entry `page-address.json`
([A worker on another machine](remote-worker.md)). That address counts for Face ID, and none while the file can't be
used: correct or remove it then. Setting another one is refused. `devices address none` still removes the stored address
in `face-id-address.json`, not the one that counts.

`face-id-address.json` serves Face ID only: it never changes where the worker connects to. When it can't be used (a
link, a wrong mode, invalid content) there is no address, and `devices address` says so; setting or removing replaces or
deletes the entry itself, never what a link points to. Worker and command read the address with the same function
(`DeviceFiles.ReadAddress`). `register` reads it again under the lock, so no request is left for an old address.

## What the worker checks

`POST /api/devices/start` gets a random 32-byte challenge. The worker keeps only the newest one, in memory. Every
register call uses it up, a refused one too. `PasskeyRules` then checks what the browser sent:

- the type `webauthn.create`, the challenge, the origin (exactly the address, with its port) and no `crossOrigin`;
- in the authenticator's data the hash of the host name, user present, user verified and the same credential ID;
- a P-256 key with the algorithm ES256 (-7). A counter of 0 and the backup flags are fine: synced passkeys have both.

The attestation isn't read. The name must be new on this machine, whatever its case, the passkey too, and a machine has
at most 20 devices. The command checks these again after the `y`.

## The code

8 digits from a SHA-256 over a fixed context, the address, the challenge, the credential ID, the public key and the
name, one per line; none of them can hold a line break. The page works it out from its own values (`deviceCode` in
`app.js`), the command from the request file (`PasskeyRules.Code`). It is never sent, stored or logged. A test on each
side holds both to the same fixed values.

## The files

All are in the data folder, `0600`, and are read and written only through `PrivateFolder`.

| File | Holds | Written by |
|---|---|---|
| `device-request.json` | the one device that waits for the command; a newer one replaces it | the worker; the command deletes it |
| `devices.json` | the trusted devices: name, credential ID, public key, address, date | only the command, under the lock `.prwatch-devices.lock` |
| `face-id-address.json` | the page's address for Face ID | only the command, under the same lock |
| `face-id-required.json` | nothing: that it is there says that taps and settings need Face ID | the command after it saved a device; the worker at its start, at a tap and at a settings change, when `devices.json` is there without it |

- After the question the command reads both files again under the lock. If the request is gone, expired or another one,
  it saves nothing and says so. On a yes it deletes the request before it saves, so no yes counts twice, even when
  saving fails. On a no it deletes only the request it showed.
- A `devices.json` that can't be used (a link, a wrong mode, invalid content) stops everything: nothing is registered,
  removed or overwritten until it is corrected or deleted by hand. A missing file is an empty list; removing the last
  device leaves an empty one. For taps and settings a missing file doesn't mean "no Face ID": see
  [Register again](#register-again).
- PRWatch never deletes `face-id-required.json`. When it can't be written, `devices.json` itself still counts and the
  next tap tries again.

## The routes

`GET /api/devices`, `POST /api/devices/start`, `POST /api/devices/register` and `POST /api/prs/challenge` need the token
and take `?worker=` as the other routes do. No route and no link message trusts or removes a device. A
refusal is `{"error": <code>}`:
`invalid_registration` 400, `save_failed` 500 and the others 409: `not_on_windows`, `no_address`, `challenge_expired`,
`name_taken`, `already_registered`, `too_many_devices`, `devices_unreadable`; a tap's codes are
[above](#how-a-tap-is-signed). No challenge, signature, credential ID or key is logged.

`DeviceRegistrationTests` runs the routes and the command on one data folder, `DevicesCommandTests` the command alone
and `DevicesWebAppTests.cs` the page. `FaceIdTapTests` checks signed taps at the worker, `FaceIdRouteTests.cs` through
the routes, `SeveralWorkersTests` with two machines and `FaceIdTapWebAppTests.cs` on the page. For settings these are
`FaceIdSettingsTests`, the same two for the routes, and `FaceIdSettingsWebAppTests.cs`.
