# Devices for Face ID

A device is registered on each machine separately: the page makes a passkey, and a command on the machine trusts it.
Registering is all there is so far. Nothing asks for Face ID yet: taps, consents and settings work the same with and
without a registered device.

**Register a device only on a page server you trust.** The code protects against a mix-up and against somebody else who
registers at the same time, not against a tampered page server. Such a server also serves the page itself, so it could
register another device and still show you the code that the machine expects.

## Register a device

1. Open the page at its Tailscale address in Safari, then Settings, "Face ID". The page at `127.0.0.1` has no button
   and names the address to open.
2. Tap Register, give the device a name (1 to 40 letters, digits, spaces, dots, underscores or dashes), tap
   Continue with Face ID and confirm.
3. Run the command on the machine, compare the code and answer `y` only if it is the same:

```
scripts/launch-agent.sh devices confirm
```

All of it must be done within 5 minutes from the tap on Register. Then start again.

| Command | What it does |
|---|---|
| `scripts/launch-agent.sh devices` | lists the devices with the date and the address each was registered for |
| `scripts/launch-agent.sh devices confirm` | shows the waiting device's name, address and code, then asks `[y/N]` |
| `scripts/launch-agent.sh devices remove <name>` | removes a device; quote a name with spaces |

Without the script run `PRWatch.Worker devices …` in the app folder; it also takes `--TokenFile`, whose folder is the data
folder. The command needs no running worker and opens no connection. An installed version from before this command
doesn't know it: update PRWatch first.

| Exit code | When |
|---|---|
| 0 | listed, saved or removed |
| 1 | no `y`, nothing waiting, an unknown name, a list that can't be read, a failed lock or save, or Windows |
| 2 | an unknown, repeated or missing word or option |

- The passkey is synced through iCloud, so it works on all your Apple devices
  ([record 013](decisions/013-allow-synced-passkeys.md)).
- With several machines, register on each one. Each registration makes its own passkey, named after the machine.
- A passkey belongs to a host name. After a new host name or port, register again; the old entry stays in the list until
  you remove it.
- A declined, expired or removed passkey stays in the iPhone's Passwords app until you delete it there. The machine
  can't delete it.
- On Windows it doesn't work yet; the command and the page say so and nothing is changed.

## The address

The worker takes the page's address only from its own setup, never from a message of the page:

1. With an entry `page-address.json` ([A worker on another machine](remote-worker.md)) it is that address, and none while
   the entry can't be used.
2. Without the entry it is `--TailnetHost` and `--TailnetPort`, which the page server hands to the worker it starts
   (`scripts/launch-agent.sh install --release --tailnet-host <host>`, with `--tailnet-port <port>` for a port other
   than 443). Without `--release` that command builds from source and removes the updater.

Without an address nothing can be registered (`no_address`), and the page shows that install command. It changes nothing
while an entry `page-address.json` can't be used, because the entry wins: correct or remove that file first.

The command `devices` knows the address only from a usable `page-address.json`: with one that differs it marks a device
"must be registered again". Otherwise it can't tell, and only shows the address of each device.

## What the worker checks

`POST /api/devices/start` gets a random 32-byte challenge. The worker keeps only the newest one, in memory. Every register
call uses it up, a refused one too. `PasskeyRules` then checks what the browser sent:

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

Both are in the data folder, `0600`, and are read and written only through `PrivateFolder`.

| File | Holds | Written by |
|---|---|---|
| `device-request.json` | the one device that waits for the command; a newer one replaces it | the worker; the command deletes it |
| `devices.json` | the trusted devices: name, credential ID, public key, address, date | only the command, under the lock `.prwatch-devices.lock` |

- After the question the command reads both files again under the lock. If the request is gone, expired or another one, it
  saves nothing and says so. On a yes it deletes the request before it saves, so no yes counts twice, even when saving
  fails. On a no it deletes only the request it showed.
- A `devices.json` that can't be used (a link, a wrong mode, invalid content) stops everything: nothing is registered,
  removed or overwritten until it is corrected or deleted by hand. A missing file is an empty list; removing the last
  device leaves an empty one.

## The routes

`GET /api/devices`, `POST /api/devices/start` and `POST /api/devices/register` need the token and take `?worker=` as the
other routes do. No route and no link message trusts or removes a device. A refusal is `{"error": <code>}`:
`invalid_registration` 400, `save_failed` 500 and the others 409: `not_on_windows`, `no_address`, `challenge_expired`,
`name_taken`, `already_registered`, `too_many_devices`, `devices_unreadable`. Neither the challenge nor a key is logged.

`DeviceRegistrationTests` runs the routes and the command on one data folder, `DevicesCommandTests` the command alone and
`DevicesWebAppTests.cs` the page.
