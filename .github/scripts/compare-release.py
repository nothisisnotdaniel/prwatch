"""Compares two PRWatch release tarballs member by member, without extracting anything.

Usage: python3 -I .github/scripts/compare-release.py [--signed] <built.tar.gz> <downloaded.tar.gz>

Exits 0 only when both archives hold the same member names under one top folder, each a regular file or a
directory, with the same type, the same mode (permission, setuid, setgid and sticky bits: mode & 0o7777, so file
type bits above them are ignored) and the same bytes. The one exception is PRWatch.staticwebassets.endpoints.json
in the top folder: its two JSON documents must be equal once every ResponseHeaders entry named Last-Modified has
its value replaced, and each replaced value must be an HTTP date.

With --signed the downloaded build was signed again after the publish, so PRWatch, PRWatch.Worker, createdump and
*.dylib in the top folder may differ in their signature, and only there. Each must be a 64-bit thin Mach-O file on
both sides, with one LC_CODE_SIGNATURE and one __LINKEDIT segment, both ending at the end of the file. The signature
must start at the same offset; its bytes, its size in LC_CODE_SIGNATURE and the file and vm size of __LINKEDIT may
differ. Every other byte must be the same. What the signature itself says is not checked here
(verify-signature.sh does that).

Exits 1 with one fixed line on stderr (naming the member, escaped, never its contents) on any difference, on a
symlink, hard link, device or other member type, on an absolute name, a ".." or "." component, a name outside the
one top folder or a duplicate name, on a member of either archive, file or directory, with an unsafe mode (any of
the setuid, setgid, sticky, group-write or other-write bits, mode & 0o7022, even when both archives agree on it),
and on an unreadable archive; exits 2 on a wrong argument count. The archives come from a build job that is not
trusted, so the script only reads them: no extraction, no link is followed.
"""

import json
import re
import struct
import sys
import tarfile
import zlib

ENDPOINTS = "PRWatch.staticwebassets.endpoints.json"
# fullmatch with ASCII digits: "$" alone would also accept a trailing newline, "\d" alone any Unicode digit.
HTTP_DATE = re.compile(r"^[A-Z][a-z]{2}, \d{2} [A-Z][a-z]{2} \d{4} \d{2}:\d{2}:\d{2} GMT$", re.ASCII)
PLACEHOLDER = "Last-Modified"
CHUNK = 1 << 16
MAX_JSON = 64 << 20
MAX_SHOWN = 200
# Permission bits plus setuid, setgid and sticky; some tar writers keep file type bits above these.
MODE_BITS = 0o7777
# Never shipped, on a file or a directory: setuid 0o4000, setgid 0o2000, sticky 0o1000, group-write 0o020 and
# other-write 0o002.
UNSAFE_BITS = 0o7022
# --signed: the files the release workflow signs, besides *.dylib, all in the top folder.
SIGNED = ("PRWatch", "PRWatch.Worker", "createdump")
MAX_MACHO = 256 << 20
MACHO_64 = 0xFEEDFACF
LC_SEGMENT_64 = 0x19
LC_CODE_SIGNATURE = 0x1D
# The page size of arm64: codesign rounds the vm size of __LINKEDIT up to it.
PAGE = 1 << 14


class Mismatch(Exception):
    """One failure: its message is the whole stderr line."""


def shown(name):
    """A member name as one safe line: JSON-escaped (no control characters), capped in length."""
    text = json.dumps(name, ensure_ascii=True)
    if len(text) > MAX_SHOWN:
        text = text[:MAX_SHOWN] + "..."
    return text


def members(archive, label):
    """The checked members of one open archive, by name, and the top folder."""
    found = {}
    top = None
    for member in archive:
        name = member.name
        if member.isdir():
            name = name.rstrip("/")
        if name.startswith("/"):
            raise Mismatch(f"{label} has a member with an absolute name: {shown(name)}")
        parts = name.split("/")
        if ".." in parts:
            raise Mismatch(f"{label} has a member with a .. component: {shown(name)}")
        if "" in parts or "." in parts:
            raise Mismatch(f"{label} has a member with an empty or . component: {shown(name)}")
        if top is None:
            top = parts[0]
        elif parts[0] != top:
            raise Mismatch(f"{label} has a member outside the top folder: {shown(name)}")
        if member.issym():
            raise Mismatch(f"{label} has a symlink: {shown(name)}")
        if member.islnk() or member.ischr() or member.isblk() or member.isfifo():
            raise Mismatch(f"{label} has a hard link or device: {shown(name)}")
        if member.issparse() or not (member.isreg() or member.isdir()):
            raise Mismatch(f"{label} has a member that is neither a file nor a directory: {shown(name)}")
        if len(parts) == 1 and not member.isdir():
            raise Mismatch(f"{label} has a top member that is not a folder: {shown(name)}")
        if name in found:
            raise Mismatch(f"{label} has a duplicate member: {shown(name)}")
        if member.mode & UNSAFE_BITS:
            raise Mismatch(f"{label} has a member with an unsafe mode {member.mode & MODE_BITS:04o}: {shown(name)}")
        found[name] = member
    if top is None:
        raise Mismatch(f"{label} has no members")
    return found, top


def same_bytes(left, right):
    """True when both streams hold the same bytes, read in chunks."""
    while True:
        a = left.read(CHUNK)
        b = right.read(CHUNK)
        if a != b:
            return False
        if not a:
            return True


def no_duplicate_keys(pairs):
    """A JSON object hook that refuses a key given twice."""
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate key")
        result[key] = value
    return result


def no_constant(_):
    """A JSON constant hook that refuses NaN, Infinity and -Infinity."""
    raise ValueError("non-standard constant")


def normalised(stream, name, label):
    """The endpoints document as canonical text, every Last-Modified header value checked and replaced."""
    data = stream.read(MAX_JSON + 1)
    if len(data) > MAX_JSON:
        raise Mismatch(f"{label} has an endpoints file that is too large: {shown(name)}")
    try:
        document = json.loads(data.decode("utf-8"), object_pairs_hook=no_duplicate_keys, parse_constant=no_constant)
    except (ValueError, RecursionError):
        raise Mismatch(f"{label} has an endpoints file that is not valid JSON: {shown(name)}") from None

    def walk(node):
        if isinstance(node, dict):
            headers = node.get("ResponseHeaders")
            if isinstance(headers, list):
                for header in headers:
                    if isinstance(header, dict) and header.get("Name") == "Last-Modified":
                        value = header.get("Value")
                        if not isinstance(value, str) or not HTTP_DATE.fullmatch(value):
                            raise Mismatch(f"{label} has a malformed Last-Modified value in: {shown(name)}")
                        header["Value"] = PLACEHOLDER
            for value in node.values():
                walk(value)
        elif isinstance(node, list):
            for value in node:
                walk(value)

    try:
        walk(document)
        return json.dumps(document, ensure_ascii=True, separators=(",", ":"))
    except RecursionError:
        raise Mismatch(f"{label} has an endpoints file that is too deep: {shown(name)}") from None


def unsigned(stream, name, label):
    """The bytes of a Mach-O file before its signature, the three sizes that signing changes set to zero."""

    def malformed(what):
        return Mismatch(f"{label} has a Mach-O file with {what}: {shown(name)}")

    data = stream.read(MAX_MACHO + 1)
    if len(data) > MAX_MACHO:
        raise Mismatch(f"{label} has a Mach-O file that is too large: {shown(name)}")
    if len(data) < 32 or struct.unpack_from("<I", data)[0] != MACHO_64:
        raise Mismatch(f"{label} has a file that is not a 64-bit thin Mach-O: {shown(name)}")
    count, size = struct.unpack_from("<II", data, 16)
    end = 32 + size
    if end > len(data):
        raise malformed("malformed load commands")
    signature = None
    linkedit = None
    at = 32
    for _ in range(count):
        if end - at < 8:
            raise malformed("malformed load commands")
        command, length = struct.unpack_from("<II", data, at)
        if length < 8 or length % 8 or length > end - at:
            raise malformed("malformed load commands")
        if command == LC_CODE_SIGNATURE:
            if signature is not None:
                raise malformed("two LC_CODE_SIGNATURE commands")
            if length != 16:
                raise malformed("malformed load commands")
            signature = at
        elif command == LC_SEGMENT_64:
            if length < 72:
                raise malformed("malformed load commands")
            if data[at + 8:at + 24].rstrip(b"\0") == b"__LINKEDIT":
                if linkedit is not None:
                    raise malformed("two __LINKEDIT segments")
                linkedit = at
        at += length
    if at != end:
        raise malformed("malformed load commands")
    if signature is None:
        raise malformed("no LC_CODE_SIGNATURE command")
    if linkedit is None:
        raise malformed("no __LINKEDIT segment")

    start, signature_size = struct.unpack_from("<II", data, signature + 8)
    vm_size, file_start, file_size = struct.unpack_from("<QQQ", data, linkedit + 32)
    if start + signature_size != len(data):
        raise malformed("a signature that does not end at the end of the file")
    if file_start + file_size != len(data):
        raise malformed("a __LINKEDIT segment that does not end at the end of the file")
    if start < end or start < file_start:
        raise malformed("a signature outside __LINKEDIT")
    if not file_size <= vm_size < file_size + PAGE:
        raise malformed("a wrong vm size of __LINKEDIT")

    kept = bytearray(data[:start])
    kept[signature + 12:signature + 16] = bytes(4)
    kept[linkedit + 32:linkedit + 40] = bytes(8)
    kept[linkedit + 48:linkedit + 56] = bytes(8)
    return kept


def same_unsigned(left, right, name):
    """Fails unless both Mach-O files are the same outside their signature."""
    built = unsigned(left, name, "built")
    downloaded = unsigned(right, name, "downloaded")
    if len(built) != len(downloaded):
        raise Mismatch(f"signature offset differs: {shown(name)}")
    if built != downloaded:
        raise Mismatch(f"file bytes differ outside the signature: {shown(name)}")


def is_signed(name):
    """True for a member that the release workflow signs."""
    parts = name.split("/")
    return len(parts) == 2 and (parts[1] in SIGNED or parts[1].endswith(".dylib"))


def compare(built_path, downloaded_path, signed=False):
    archives = []
    try:
        for path, label in ((built_path, "built"), (downloaded_path, "downloaded")):
            try:
                archive = tarfile.open(path, mode="r:gz")
            except (tarfile.TarError, OSError, EOFError, zlib.error):
                raise Mismatch(f"cannot read the {label} archive") from None
            archives.append(archive)
        built, downloaded = archives
        try:
            built_members, top = members(built, "built")
            downloaded_members, _ = members(downloaded, "downloaded")
        except (tarfile.TarError, OSError, EOFError, zlib.error):
            raise Mismatch("cannot read an archive") from None

        for name in sorted(built_members):
            if name not in downloaded_members:
                raise Mismatch(f"member missing from downloaded: {shown(name)}")
        for name in sorted(downloaded_members):
            if name not in built_members:
                raise Mismatch(f"extra member in downloaded: {shown(name)}")

        endpoints = top + "/" + ENDPOINTS
        for name in sorted(built_members):
            left = built_members[name]
            right = downloaded_members[name]
            if left.isdir() != right.isdir():
                raise Mismatch(f"member type differs: {shown(name)}")
            if (left.mode & MODE_BITS) != (right.mode & MODE_BITS):
                raise Mismatch(f"mode differs: {shown(name)}")
            if left.isdir():
                continue
            try:
                left_stream = built.extractfile(left)
                right_stream = downloaded.extractfile(right)
                if left_stream is None or right_stream is None:
                    raise Mismatch(f"cannot read member: {shown(name)}")
                if name == endpoints:
                    if normalised(left_stream, name, "built") != normalised(right_stream, name, "downloaded"):
                        raise Mismatch(f"endpoints file differs outside Last-Modified: {shown(name)}")
                elif signed and is_signed(name):
                    same_unsigned(left_stream, right_stream, name)
                elif not same_bytes(left_stream, right_stream):
                    raise Mismatch(f"file bytes differ: {shown(name)}")
            except (tarfile.TarError, OSError, EOFError, zlib.error):
                raise Mismatch(f"cannot read member: {shown(name)}") from None
    finally:
        for archive in archives:
            archive.close()


def main(argv):
    signed = argv[1:2] == ["--signed"]
    paths = argv[2:] if signed else argv[1:]
    if len(paths) != 2:
        print("usage: compare-release.py [--signed] <built.tar.gz> <downloaded.tar.gz>", file=sys.stderr)
        return 2
    try:
        compare(paths[0], paths[1], signed)
    except Mismatch as error:
        print(str(error), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
