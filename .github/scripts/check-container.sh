#!/bin/sh
# Starts a packed container the way it is meant to run and checks its health answer (docs/container.md).
#
# Usage: sh .github/scripts/check-container.sh <prwatch-<version>-linux-arm64.tar.gz> <version>
#
# Needs an arm64 Linux machine with Docker and sudo (for a data folder that belongs to the container's user). The root
# file system is read-only, the user is an ordinary one without any capability, and only a fresh 0700 data folder can
# be written. Passes only when GET /health answers 200 with exactly this version within 60 s. The container and its data
# folder are removed in every case.
set -eu

fail() {
    echo "$1" >&2
    exit 1
}

[ "$#" -eq 2 ] || fail "usage: check-container.sh <file> <version>"
FILE=$1
VERSION=$2
IMAGE="localhost/prwatch:$VERSION"
NAME="prwatch-check-$$"
URL="http://127.0.0.1:8101/health"
# A placeholder: the image names no host, and the page doesn't start without one.
HOST="prwatch.example.ts.net"
# Each try takes at most 1 s for the request and 1 s of waiting, so all of them take at most 60 s.
TRIES=30

MACHINE=$(uname -m)
[ "$MACHINE" = aarch64 ] || fail "This machine is $MACHINE, not aarch64"

WORK=$(mktemp -d)
cleanup() {
    docker rm --force "$NAME" >/dev/null 2>&1 || true
    sudo rm -rf "$WORK" || true
}
trap cleanup EXIT
trap 'exit 1' HUP INT TERM

# An image with this name from a build on this machine must not stand in for the file.
docker image rm --force "$IMAGE" >/dev/null 2>&1 || true
docker load --input "$FILE"
PLATFORM=$(docker image inspect --format '{{.Os}}/{{.Architecture}}' "$IMAGE")
[ "$PLATFORM" = linux/arm64 ] || fail "The image is for $PLATFORM, not linux/arm64"
OWNER=$(docker image inspect --format '{{.Config.User}}' "$IMAGE")
case $OWNER in
    0* | *:0* | *[!0-9:]* | *:*:* | :* | *:) fail "The image's user is not an ordinary numeric user:group" ;;
    *:*) ;;
    *) fail "The image's user is not an ordinary numeric user:group" ;;
esac

sudo install -d -m 0700 -o "${OWNER%:*}" -g "${OWNER#*:}" "$WORK/data"
docker run --detach --name "$NAME" --pull never --platform linux/arm64 --read-only --cap-drop ALL \
    --security-opt no-new-privileges --network host --volume "$WORK/data:/data" \
    "$IMAGE" --TailnetHost "$HOST"

EXPECTED="{\"version\":\"$VERSION\"}
200"
ANSWER=""
while [ "$TRIES" -gt 0 ]; do
    TRIES=$((TRIES - 1))
    if ANSWER=$(curl --silent --noproxy '*' --max-time 1 --write-out '\n%{http_code}' "$URL"); then
        break
    fi
    ANSWER=""
    RUNNING=$(docker inspect --format '{{.State.Running}}' "$NAME")
    if [ "$RUNNING" != true ]; then
        docker logs "$NAME" >&2 || true
        fail "The container stopped before it answered"
    fi
    sleep 1
done
if [ -z "$ANSWER" ]; then
    docker logs "$NAME" >&2 || true
    fail "The container did not answer within 60 s"
fi
[ "$ANSWER" = "$EXPECTED" ] || fail "The health check did not answer 200 with version $VERSION"

# What the running program really has, not only what was asked for.
RUNNING=$(docker inspect --format '{{.State.Running}}' "$NAME")
[ "$RUNNING" = true ] || fail "The container stopped after it answered"
READ_ONLY=$(docker inspect --format '{{.HostConfig.ReadonlyRootfs}}' "$NAME")
[ "$READ_ONLY" = true ] || fail "The container's root file system is not read-only"
STATUS=$(docker exec "$NAME" cat /proc/1/status)
RUN_AS=$(printf '%s\n' "$STATUS" | awk '$1 == "Uid:" { print $2 ":" $3 }')
[ "$RUN_AS" = "${OWNER%:*}:${OWNER%:*}" ] || fail "The program does not run as the image's user"
CAPABILITIES=$(printf '%s\n' "$STATUS" | awk '$1 == "CapEff:" || $1 == "CapPrm:" || $1 == "CapBnd:" { print $2 }' | sort -u)
[ "$CAPABILITIES" = 0000000000000000 ] || fail "The program has capabilities"
NO_NEW=$(printf '%s\n' "$STATUS" | awk '$1 == "NoNewPrivs:" { print $2 }')
[ "$NO_NEW" = 1 ] || fail "The program can gain new privileges"

echo "Machine: $MACHINE"
echo "User id: ${OWNER%:*}"
echo "Read-only root file system: $READ_ONLY"
echo "Health check answered with version: $VERSION"
