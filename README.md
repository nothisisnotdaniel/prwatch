# PRWatch

A small app on the Mac that watches the open pull requests of the factory and its projects, has them reviewed by
the factory (`/factory pr --headless`) and shows them in a web app on the Mac and the iPhone. The conventions and
safety rules are in `CLAUDE.md`.

It is two programs in one folder. `PRWatch` serves the web app and starts `PRWatch.Worker`, which polls, checks and runs
the reviews and listens on no port. They stop together, and a worker that ends on its own is started again; until then
the page says that the review worker isn't running. See `docs/worker-link.md`.

The page and the worker can also run on two machines, paired once by a matching code (`PRWatch.Worker connect
https://<host>`). Every Merge, Consent, Review and Cancel through such a page needs Face ID on a device that the
worker's machine trusts, and so does every change of the settings; before the first device the page can only switch
PRWatch off. "Turn all off" needs only the page's token (until #157). While no worker is known, any machine that reaches
the page server can pair first. See `docs/remote-worker.md`. Up to 20 machines can be paired
with one page, which shows each with its own switch, settings and pull requests. See `docs/several-workers.md`.

The page shows the factory roots and the `claude` program but can't change them. Change them on the worker's machine, for
example with `scripts/launch-agent.sh paths --claude-root <folder>`; it shows the old and new value and asks first. An
installed version from before this command doesn't know it, so update PRWatch first. See `docs/settings-paths.md`.

In Settings, "Face ID" registers a device (its passkey) on a machine. First tell that machine the page's Tailscale
address with `scripts/launch-agent.sh devices address <address>`. After registering, `devices confirm` there shows a
code to compare and asks before it trusts the device. `devices` lists and `devices remove <name>` removes. Do this only
on a page server you trust. From the first device on, every Merge, Consent, Review and Cancel of that machine and every
change of its settings, switching it off included, asks for Face ID or Touch ID, so open the page at its Tailscale
address then: the one at `127.0.0.1` can't tap or change settings any more. There is
no way back to the token alone. See `docs/face-id-devices.md`.

Before each review PRWatch checks with `git ls-remote` that the PR's head can be fetched, and with `gh api` (a request
for the logged-in user) that the GitHub CLI's login works; until both pass, the PR's row shows that it waits, and the
next poll tries again. The check and the review's git reach GitHub over HTTPS with the login of the GitHub CLI, not
over SSH: `gh` must be installed and logged in (`gh auth status`).

Several machines can watch the same repositories. Before a review or merge PRWatch puts its own label on the pull
request, for example `prwatch: pi 3f2a91bc`, and takes it off afterwards, so only one machine works on it at a time.
The login of the GitHub CLI must be allowed to create and set labels. A pull request that another machine reviewed is
not reviewed again until you push or tap Review, and a later review gets the other machine's findings. Don't set or
remove these labels by hand: a review whose label is gone stops, and for a trusted author PRWatch then tries once
more. If a row keeps saying that the tag couldn't be read or set, see "If a row stays on `tag_failed`" in
`docs/review-tag.md`.

A review run that ends without a finished review shows as failed, with a short reason. For a trusted author PRWatch
tries once more on its own; after that, Review again in the PR's row starts another run. PRWatch reviews only pull
requests into `develop` (and releases into `main`); on any other the row says so and nothing is started.

Measured on 2026-11-29 with the screen locked, from an interactive session's shell with the check's environment:
`gh auth token` succeeded, and `git ls-remote` of a private repo succeeded with `gh` as git's credential helper and
failed without it. Nothing is shown yet about a whole review while the screen is locked, or about a locked keychain.

Build and test from this folder with `dotnet test` (after the RoomKit setup below).

On Windows x64 PRWatch builds from source and shows the open pull requests of a Claude factory on the same PC; reviews and
actions don't work there yet. See [docs/windows.md](docs/windows.md) for how to build and start it, including the token
for RoomKit.

## RoomKit

PRWatch is built on the shared library RoomKit from the repo `nothisisnotdaniel/roomkit`. It ships as the NuGet
package `RoomKit` on GitHub Packages (`https://nuget.pkg.github.com/nothisisnotdaniel/index.json`). See
[RoomKit's docs](https://github.com/nothisisnotdaniel/roomkit/blob/main/docs/roomkit.md) for the API and the scripts.

`nuget.config` takes `RoomKit` only from the source `github` (that feed) and every other package only from
nuget.org. GitHub Packages needs a sign-in even to read, so set it up once on each Mac that builds PRWatch:

1. Create a classic personal access token on GitHub with only the `read:packages` scope.
2. Store it in your login keychain (the command asks for the token, so it stays out of your shell history):

   ```sh
   security add-generic-password -s prwatch-github-packages -a <user> -T '' -w
   ```

   `<user>` is your GitHub user name. With `-T ''` no program, not even `/usr/bin/security`, may read the token
   without asking you, so the keychain asks every time it is read: `scripts/restore.sh` shows a prompt, and you
   allow it once per run with "Allow", not "Always Allow" (that would let `security` read it silently again). If
   you stored the item without `-T ''`, delete it with
   `security delete-generic-password -s prwatch-github-packages` and add it again with the command above.

   Or put the single line `<user>:<token>` into
   `~/Library/Application Support/PRWatch/github-packages` and `chmod 600` it. The token is never committed: don't
   put it in `nuget.config` or any other file of this repo. A token in the 0600 file can still be read by any code
   that runs as you, including `/factory pr` test runs of untrusted PR code, so the keychain is the safer choice.
3. Run `scripts/restore.sh` once, before `dotnet build` or `dotnet test`, and again after a RoomKit version bump.
   It sets `NuGetPackageSourceCredentials_github=Username=<user>;Password=<token>` for that one `dotnet restore`
   only. After that, build and test take RoomKit from `~/.nuget/packages` and need no token. After a successful
   restore it checks the SHA-256 of the restored `roomkit.<v>.nupkg` against `roomkit.sha256` (not the attestation,
   which stays in CI); a missing or different package is removed from the NuGet packages folder and the script
   exits 4, so no build uses it. Run it in a GUI session on the Mac: it does not work over SSH, because the
   keychain prompt must be shown and answered there.

Never export the PAT globally (for example `export NuGetPackageSourceCredentials_github=...` in `~/.zprofile`):
every process started from that shell would inherit it, including the factory's `/factory pr` test runs of
untrusted PR code.

CI does not need a token of yours: it uses `GITHUB_TOKEN` only on the `Restore` steps, in jobs that have just
`contents: read` and `packages: read`. The step after it, "Check the RoomKit package", checks the restored package
against `roomkit.sha256` and its build-provenance attestation from roomkit's `release.yml` on `main` before anything
is built.

The version is pinned exactly in `src/PRWatch/PRWatch.csproj` (`Version="[x.y.z]"`), and the same in
`src/PRWatch.Worker/PRWatch.Worker.csproj`. A version bump changes both and `roomkit.sha256` in the same commit, and
refreshes `scripts/launch-agent.sh` and `scripts/updater.sh` from the new package. Three blocks are PRWatch's and must
be kept: the one between `# roomkit:app-begin` and `# roomkit:app-end`, the one between `# prwatch:worker-begin` and
`# prwatch:worker-end` at the end of `verify_signature`, and in `launch-agent.sh` also the one between
`# prwatch:paths-begin` and `# prwatch:paths-end`, right before the first `case ${1:-}`.

## Releases and prereleases

A merged pull request from `develop` into `main` titled `release vX.Y.Z` makes the release `vX.Y.Z`. Every push to
`develop` whose tests pass makes a GitHub prerelease `vX.Y.Z-develop.N`, where `X.Y.Z` is the next patch after the
highest release and `N` the number of the Release run; a push that changes only `backlog.md` or files in `backlog/`
makes none. The stable update channel ignores prereleases. After a release `vX.Y.Z` the prereleases at or below it are
deleted with their tags (pruning); if that fails, the release still counts.

Prereleases are built like releases, with `SHA256SUMS` and a build-provenance attestation for each file. Both also hold the
page as an arm64 Linux container ([docs/container.md](docs/container.md)). The Mac programs of both are ad-hoc
signed until `signing-cert.sha1` is committed, then signed with the certificate `PRWatch Release`
([docs/signing.md](docs/signing.md)).
