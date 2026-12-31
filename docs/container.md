# The page as a Linux container

Every release, prereleases too, holds the page as a container for arm64 Linux: `prwatch-<version>-linux-arm64.tar.gz`,
next to the Mac file, in `SHA256SUMS` and with its own proof of origin. `docker load --input
prwatch-<version>-linux-arm64.tar.gz` gives the image `localhost/prwatch:<version>`. No registry is involved. Setup
files for a server are not part of it.

## What is in it

- The base, `mcr.microsoft.com/dotnet/aspnet` on Ubuntu, with .NET itself. The one `FROM` line of
  `container/Dockerfile` names an exact version and its digest.
- Exactly one layer above it: `/app`, the publish output of `src/PRWatch` without the worker (`-p:PageOnly=true`).
- No login, token, signing secret or host name. The token for the RoomKit package is only in the environment of the
  `Restore` step, never in the build folder or in a `docker` call.

It starts `/app/PRWatch --RemoteWorkers true --TokenFile /data/access-token` as user and group 1654, never as root.
The page listens on `127.0.0.1:8101` only, so it needs the host's network. It refuses to start without the host of its
address, which you append to the command:

```
docker run --read-only --cap-drop ALL --security-opt no-new-privileges --network host \
  --volume <data folder>:/data localhost/prwatch:<version> --TailnetHost <host>
```

`/data` is the only place it writes to. The folder must belong to user 1654 and have mode `0700`; the page makes its
access token there at the first start. .NET's diagnostics are off, because they would need a writable `/tmp`.

Check a download before you load it: `gh attestation verify <file> --repo nothisisnotdaniel/prwatch --source-ref
refs/heads/main` for a release. For a prerelease it is `--source-ref refs/heads/develop`. Without `--source-ref` a
prerelease's file passes as a release's too.

## How it is checked

Two jobs of `release.yml` build it on separate arm64 Linux machines, with read permissions only:

1. `linux` publishes the page, builds the image (`.github/scripts/build-container.sh`) and hands on the file and its
   hash. The script refuses a publish output that holds the worker, and an image that is not the pinned base plus one
   layer. `.github/scripts/container-image.py pack` then writes the file in one fixed form.
2. `linux-verify` builds it again and compares its own file with the downloaded one (`container-image.py compare`).
   The platform, the settings of the image and the base layers must be the same. The layer above them goes through
   `compare-release.py`, as the Mac file does. Before that, the script reads the layer's raw headers itself: it refuses
   every form that Docker could read in another way than Python, such as a global header or a GNU long name. The raw
   headers, with names, sizes, modes, owners and attributes, must match too. Only times may differ. A file anywhere else
   in the image, or anything else in the downloaded file, fails.
3. Only then does it start the downloaded file (`.github/scripts/check-container.sh`): read-only, as the ordinary
   user, without capabilities, with a new data folder and a placeholder host. `GET /health` must answer 200 with
   exactly the release's version within 60 seconds. The log shows the machine, the user, the read-only flag and the
   version.

`release` needs both jobs. It runs nothing from the repository and takes each file only when its bytes match both
hashes. So if the container can't be built, differs or doesn't start, there is no Mac release either. When the two
builds differ, the log of "Compare the containers" names the first difference.

CI's `container` job does the same on every pull request that runs the tests, with two builds on one machine.

What this doesn't show: both builds use the same runner image, .NET SDK and RoomKit package, so a fault in one of
those is in both files. The base is trusted by its digest and isn't built again.

## How its Linux base is updated

Dependabot (`.github/dependabot.yml`) opens at most one pull request once a month, into `develop`, when there is a
newer version of the base. It changes the version and digest in the `FROM` line. CI builds and starts the container
with it; you give Consent and Merge by tap. The .NET runtime in the container comes from the base, so this pull
request updates it too. A new major version of .NET is not offered: it comes together with the project's own target
framework. For an urgent fix, change the `FROM` line by hand in the same way.

## Room in the updater's list of releases

On the `develop` channel the Mac's updater reads a list of up to 100 releases and refuses one over 1 MiB. In December
2026 a release took about 7.5 KB of it, and the container file adds about 1.8 KB: about 0.93 MB for 100 releases.
There is little room left, so another file per release needs a look at that limit first. Pruning keeps the list short.
