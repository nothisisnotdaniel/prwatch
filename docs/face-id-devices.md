# Devices for Face ID

A device is registered on each machine separately: the page makes a passkey, and a command on the machine trusts it.
Registering is all there is so far. Nothing asks for Face ID yet: taps, consents and settings work the same with and
without a registered device.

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

- After the question the command reads both files again under the lock. If the request is gone, expired or another one,
  it saves nothing and says so. On a yes it deletes the request before it saves, so no yes counts twice, even when
  saving fails. On a no it deletes only the request it showed.
- A `devices.json` that can't be used (a link, a wrong mode, invalid content) stops everything: nothing is registered,
  removed or overwritten until it is corrected or deleted by hand. A missing file is an empty list; removing the last
  device leaves an empty one.

## The routes

`GET /api/devices`, `POST /api/devices/start` and `POST /api/devices/register` need the token and take `?worker=` as the
other routes do. No route and no link message trusts or removes a device. A refusal is `{"error": <code>}`:
`invalid_registration` 400, `save_failed` 500 and the others 409: `not_on_windows`, `no_address`, `challenge_expired`,
`name_taken`, `already_registered`, `too_many_devices`, `devices_unreadable`. Neither the challenge nor a key is logged.

`DeviceRegistrationTests` runs the routes and the command on one data folder, `DevicesCommandTests` the command alone
and `DevicesWebAppTests.cs` the page.
