# Decision records

Lasting decisions from `/factory grill`, one file each; read the records whose item or topic your job touches.

| Record | Title | Status | Item |
|---|---|---|---|
| [001](001-worker-connects-to-page-server.md) | The worker connects to the page server | accepted | #117 |
| [002](002-worker-key-pair.md) | Each worker proves itself with its own key pair | accepted | #113 |
| [003](003-pairing-by-matching-code.md) | Workers are paired by a matching code | accepted | #113 |
| [004](004-page-server-certificate.md) | The worker accepts only the set address with a valid certificate | accepted | #113 |
| [005](005-state-in-memory-only.md) | The page server keeps the reported state in memory only | accepted | #113 |
| [006](006-several-workers-any-machine.md) | One page can have several workers on any kind of machine | accepted | #113 |
| [007](007-tag-before-review.md) | A machine tags a pull request before it reviews it | accepted | #123 |
| [008](008-settings-per-machine.md) | Each machine keeps its own settings, off switch and limits | accepted | #123 |
| [009](009-sign-only-proven-taps.md) | Sign Game Factory requests only for a tap proven to be the user's | accepted | #125 |
| [010](010-waiting-taps.md) | Taps wait at most 24 hours and run at most once | accepted | #122 |
| [011](011-paths-only-on-the-mac.md) | Paths change only on the worker's machine | accepted | #114 |
| [012](012-register-devices-per-machine.md) | Register Face ID devices on each machine | accepted | #134 |
| [013](013-allow-synced-passkeys.md) | Allow passkeys that are synced through iCloud | accepted | #134 |
| [014](014-face-id-for-every-tap.md) | Confirm every tap with Face ID, on the Mac setup too | accepted | #140 |
| [015](015-self-signed-release-certificate.md) | Sign releases with a self-signed certificate | accepted | #141 |
| [016](016-windows-program-lookup.md) | Find programs on Windows in fixed folders or at a path set by command | accepted | #148 |
| [017](017-windows-own-page-and-worker.md) | A Windows PC runs its own page and worker, for the Claude factory first | accepted | #148 |
| [018](018-windows-taps-need-windows-hello.md) | Every tap and settings change on Windows needs Windows Hello | accepted | #150 |
| [019](019-windows-releases-checksum-only.md) | Windows releases are checked by checksum, not signed | accepted | #151 |
| [020](020-settings-changes-need-face-id.md) | Settings changes need Face ID, switching off included | accepted | #135 |
| [021](021-one-face-id-turns-all-machines-off.md) | One Face ID prompt turns all machines off | accepted | #157 |
| [022](022-connect-by-shared-number.md) | Page and worker connect by a shared number, not by version | accepted | #115 |
| [023](023-linux-container-with-every-release.md) | Release the Linux container with every release | accepted | #160 |
| [024](024-container-files-built-twice.md) | Build the container's files twice | accepted | #160 |
| [025](025-pinned-container-base.md) | Pin the container's Linux base | accepted | #160 |
| [026](026-run-every-test-on-linux.md) | Run every test on Linux | accepted | #164 |
