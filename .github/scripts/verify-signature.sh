#!/bin/sh
# Checks that a PRWatch build is signed with the pinned release certificate (signing-cert.sha1 at the repo root).
# Usage: sh .github/scripts/verify-signature.sh <folder>, from the repo root; <folder> holds the published files.
# Without signing-cert.sha1 signing is off: it says so and exits 0. An invalid file exits 1 (signing-cert.sh).
# It exits 0 only when PRWatch and PRWatch.Worker, the top-level *.dylib files and createdump (if there is one)
# verify strictly against the certificate and have the hardened runtime, each program has its own name as
# identifier and exactly the pinned designated requirement, and no other Mach-O file and no link is in <folder>.
# Any failure, also of find, file or codesign itself, exits 1 with a message on stderr; wrong usage exits 2.
set -u

LC_ALL=C
export LC_ALL

fail() {
  echo "$1" >&2
  exit 1
}

if [ $# -ne 1 ] || [ -z "$1" ]; then
  echo "usage: verify-signature.sh <folder>" >&2
  exit 2
fi
folder=$1
# A relative folder must not look like an option to find, file or codesign.
case $folder in
  /*) ;;
  *) folder=./$folder ;;
esac

if ! sha1=$(sh .github/scripts/signing-cert.sh signing-cert.sha1); then
  fail "signing-cert.sha1 is invalid"
fi
if [ -z "$sha1" ]; then
  echo "signing-cert.sha1 is missing; nothing to verify"
  exit 0
fi
# codesign prints a requirement's hash in lower case.
sha1=$(printf '%s' "$sha1" | tr 'ABCDEF' 'abcdef')
[ -d "$folder" ] || fail "There is no folder $folder"

# check_file <file> <requirement>: signed as required, with the hardened runtime.
check_file() {
  if [ ! -f "$1" ] || [ -L "$1" ]; then
    fail "${1##*/} is missing or not a regular file"
  fi
  codesign --verify --strict "-R=$2" "$1" >/dev/null 2>&1 \
    || fail "${1##*/} is not signed with the certificate in signing-cert.sha1"
  info=$(codesign -dv "$1" 2>&1) || fail "codesign can't read the signature of ${1##*/}"
  printf '%s\n' "$info" | grep -Eq '^CodeDirectory .*flags=0x[0-9a-f]+\([^)]*runtime[^)]*\)' \
    || fail "${1##*/} is not signed with the hardened runtime"
}

leaf="certificate leaf = H\"$sha1\""
for file in "$folder"/*.dylib "$folder/createdump"; do
  if [ ! -e "$file" ] && [ ! -L "$file" ]; then
    continue
  fi
  check_file "$file" "$leaf"
done
for name in PRWatch.Worker PRWatch; do
  check_file "$folder/$name" "identifier \"$name\" and $leaf"
  designated=$(codesign -d -r- "$folder/$name" 2>/dev/null) \
    || fail "codesign can't read the designated requirement of $name"
  # codesign prints an identifier of letters and digits only (PRWatch) without the quotes.
  printf '%s\n' "$designated" | grep -Fxq \
    -e "designated => identifier \"$name\" and $leaf" -e "designated => identifier $name and $leaf" \
    || fail "$name does not have the pinned designated requirement"
done

# No Mach-O file may be left outside the signed set. The list has one name per line, so no name may hold a line break.
line_break='
'
odd=$(find "$folder" -name "*$line_break*" -print) || fail "find failed in $folder"
[ -z "$odd" ] || fail "A file name holds a line break"
files=$(find "$folder" ! -type d -print) || fail "find failed in $folder"
printf '%s\n' "$files" | while IFS= read -r file; do
  name=${file#"$folder/"}
  if [ ! -f "$file" ] || [ -L "$file" ]; then
    fail "$name is not a regular file"
  fi
  case $name in
    # The loop over *.dylib above does not see a name that starts with a dot.
    */* | .*) ;;
    PRWatch | PRWatch.Worker | createdump | *.dylib) continue ;;
  esac
  type=$(file -b "$file") || fail "file failed for $name"
  # file also exits 0 when it can't open the file; it says so instead of the type.
  case $type in
    '' | "cannot open"*) fail "file can't read $name" ;;
    *Mach-O*) fail "$name is a Mach-O file that is not in the signed set" ;;
  esac
done
