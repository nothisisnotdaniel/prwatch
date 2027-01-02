#!/bin/sh
# Builds the Linux arm64 container of the page from a finished publish output and packs it (docs/container.md).
#
# Usage: sh .github/scripts/build-container.sh <publish folder> <version> <output folder>
#
# Writes <output folder>/prwatch-<version>-linux-arm64.tar.gz, which `docker load` takes and which gives
# localhost/prwatch:<version>. CI and the release's linux and linux-verify jobs run this same script. The publish
# output must hold the page and nothing of the worker. Only a copy of it, with fixed modes, is the build context.
# container-image.py then refuses an image that is not the pinned base plus exactly one layer.
set -eu

fail() {
    echo "$1" >&2
    exit 1
}

[ "$#" -eq 3 ] || fail "usage: build-container.sh <publish folder> <version> <output folder>"
PUBLISH=$1
VERSION=$2
OUTPUT=$3
SCRIPTS=$(cd "$(dirname "$0")" && pwd)
DOCKERFILE="$SCRIPTS/../../container/Dockerfile"
IMAGE="localhost/prwatch:$VERSION"

case $VERSION in
    '' | [!0-9]* | *[!0-9A-Za-z.-]*) fail "The version is not valid" ;;
esac
if [ ! -f "$PUBLISH/PRWatch" ] || [ ! -x "$PUBLISH/PRWatch" ]; then
    fail "The publish output has no program PRWatch"
fi
[ -f "$PUBLISH/wwwroot/index.html" ] || fail "The publish output has no wwwroot/index.html"
[ -f "$PUBLISH/PRWatch.deps.json" ] || fail "The publish output has no PRWatch.deps.json"
FOUND=$(find "$PUBLISH" -name 'PRWatch.Worker*')
[ -z "$FOUND" ] || fail "The publish output holds the worker"
if grep -q 'PRWatch\.Worker' "$PUBLISH/PRWatch.deps.json"; then
    fail "PRWatch.deps.json names the worker"
fi
FOUND=$(find "$PUBLISH" ! -type f ! -type d)
[ -z "$FOUND" ] || fail "The publish output holds something that is neither a file nor a folder"

BASE=$(sed -n 's/^FROM //p' "$DOCKERFILE")
case $BASE in
    *[[:space:]]*) fail "The Dockerfile must have exactly one plain FROM line" ;;
    *@sha256:*) ;;
    *) fail "The Dockerfile's base has no digest" ;;
esac

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
trap 'exit 1' HUP INT TERM
mkdir "$WORK/context"
cp -R "$PUBLISH/." "$WORK/context/"
find "$WORK/context" -type d -exec chmod 0755 {} +
find "$WORK/context" -type f -exec chmod 0644 {} +
chmod 0755 "$WORK/context/PRWatch"

# The layers of the pinned base, from its digest and not from the built image.
docker pull --quiet --platform linux/arm64 "$BASE"
docker image inspect --format '{{json .RootFS.Layers}}' "${BASE%%:*}@${BASE##*@}" >"$WORK/base.json"

# No attestation inside the image: the release attests the packed file. No cache: every build is a full one.
BUILDX_NO_DEFAULT_ATTESTATIONS=1 docker build --platform linux/arm64 --network none --no-cache \
    --file "$DOCKERFILE" --tag "$IMAGE" "$WORK/context"
docker save --output "$WORK/saved.tar" "$IMAGE"

mkdir -p "$OUTPUT"
python3 -I "$SCRIPTS/container-image.py" pack "$VERSION" "$WORK/saved.tar" "$WORK/base.json" \
    "$OUTPUT/prwatch-$VERSION-linux-arm64.tar.gz"
