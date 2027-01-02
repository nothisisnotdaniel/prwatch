#!/bin/bash
# Checks the restored RoomKit package before any build imports it: the bytes against roomkit.sha256, then the
# build-provenance attestation. The one copy of this check.
#
# Usage: bash .github/scripts/check-roomkit.sh shasum|sha256sum
#
# Run from the repository's top folder by the step "Check the RoomKit package" of every job that restores, in CI and in
# the release, with GH_TOKEN for gh. The argument names the program that hashes: shasum on macOS and Linux, sha256sum on
# Windows (Git's own). No other program is tried. Exits with 2 on any other argument.
set -eu

case "$#:${1:-}" in
  1:shasum)
    set -- shasum -a 256
    ;;
  1:sha256sum)
    # A failed hash program stops the check even after it printed a hash, as under the step's own shell: bash.
    set -o pipefail
    set -- sha256sum
    ;;
  *)
    echo "usage: check-roomkit.sh shasum|sha256sum" >&2
    exit 2
    ;;
esac

version=$(sed -n 's/.*<PackageReference Include="RoomKit" Version="\[\([0-9][0-9.]*\)\]".*/\1/p' src/PRWatch/PRWatch.csproj)
if [ -z "$version" ]; then
  echo "No pinned RoomKit version in src/PRWatch/PRWatch.csproj." >&2
  exit 1
fi
package="${NUGET_PACKAGES:-$HOME/.nuget/packages}/roomkit/$version/roomkit.$version.nupkg"
if [ ! -f "$package" ] || [ -L "$package" ]; then
  echo "RoomKit.$version.nupkg is not in the restored packages." >&2
  exit 1
fi
actual=$("$@" "$package" | awk '{ print $1 }')
pinned=""
if [ -f roomkit.sha256 ]; then
  pinned=$(awk -v name="RoomKit.$version.nupkg" 'NR == 1 && NF == 2 && $2 == name { hash = $1 } END { if (NR == 1) print hash }' roomkit.sha256)
fi
if [ -z "$pinned" ] || [ "$pinned" != "$actual" ]; then
  echo "RoomKit.$version.nupkg does not match roomkit.sha256." >&2
  exit 1
fi
# Every attestation must come from roomkit's release.yml on main, run by a merged pull request on a
# GitHub-hosted runner; true only then. A pull_request run with refs/heads/main is a closed PR running
# main's own release.yml, so "merged" rests on that workflow's merged == true gate in roomkit.
if ! verified=$(gh attestation verify "$package" --repo nothisisnotdaniel/roomkit --cert-identity https://github.com/nothisisnotdaniel/roomkit/.github/workflows/release.yml@refs/heads/main --cert-oidc-issuer https://token.actions.githubusercontent.com --source-ref refs/heads/main --deny-self-hosted-runners --format json --jq 'length > 0 and all(.[]; .verificationResult.signature.certificate | .githubWorkflowTrigger == "pull_request" and .sourceRepositoryRef == "refs/heads/main" and .runnerEnvironment == "github-hosted")') || [ "$verified" != "true" ]; then
  echo "RoomKit.$version.nupkg has no valid roomkit release attestation." >&2
  exit 1
fi
