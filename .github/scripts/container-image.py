"""Packs the page's container image into one file, and compares two such files without running or extracting them.

Usage: python3 -I .github/scripts/container-image.py pack <version> <saved.tar> <base.json> <output.tar.gz>
       python3 -I .github/scripts/container-image.py compare <version> <built.tar.gz> <downloaded.tar.gz>

pack reads what `docker save` wrote (either image store of Docker) and the layers of the pinned base (`docker image
inspect`, .RootFS.Layers). It refuses an image that is not linux/arm64, has no ordinary numeric user, or is not the
base plus exactly one layer. The file it writes has one fixed form, a gzip of a tar that `docker load` takes: the image
config as <its SHA-256>.json, each layer uncompressed as <its SHA-256>.tar in order, then manifest.json, every header
the same but for name and size.

compare reads both files in that form only: any other member, order, header, name or trailing byte is refused, so a file
can't hold one image for this script and another for Docker. Then
- the config must be the same but for the creation times and the digest of the last layer, so platform, user,
  environment, entrypoint and every base layer are the same;
- the last layer may hold only plain files and folders, in a form that Python and Docker read alike: no global header,
  no GNU long name, no extended record but the few on a fixed list;
- the last layer, whole, must pass compare-release.py (next to this script), which allows only the Last-Modified values
  in PRWatch.staticwebassets.endpoints.json to differ;
- every header of its members, as it stands in the file, must be the same but for the times.

Exits 0 on success, 1 with one line on stderr on any difference or bad file, 2 on wrong arguments. The downloaded file
comes from a build job that is not trusted.
"""

import gzip
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import zlib

BLOCK = 512
CHUNK = 1 << 20
MAX_CONFIG = 1 << 20
MAX_LAYER = 2 << 30
DIFF_ID = re.compile(r"sha256:[0-9a-f]{64}", re.ASCII)
USER = re.compile(r"[1-9][0-9]*:[1-9][0-9]*", re.ASCII)
CREATED = re.compile(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?(Z|[+-]\d{2}:\d{2})", re.ASCII)
# The raw headers of the last layer. A size record is not allowed: a layer is too small to need one.
OCTAL = re.compile(rb"[0-7]+[ \0]+|\0+")
MAX_PAX = 1 << 16
PAX_LENGTH = re.compile(rb"([1-9][0-9]{0,5}) ")
PAX_KEYS = (b"path", b"SCHILY.xattr.security.capability")
PAX_TIMES = (b"mtime", b"atime", b"ctime")
PAX_TIME = re.compile(rb"-?[0-9]{1,20}(\.[0-9]{1,20})?")
READ_ERRORS = (tarfile.TarError, OSError, EOFError, zlib.error, ValueError, RecursionError)


class Refused(Exception):
    """One failure: its message is the whole stderr line."""


def no_duplicate_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate key")
        result[key] = value
    return result


def no_constant(_):
    raise ValueError("non-standard constant")


def parse(data, what):
    try:
        return json.loads(data.decode("utf-8"), object_pairs_hook=no_duplicate_keys, parse_constant=no_constant)
    except (ValueError, RecursionError):
        raise Refused(f"{what} is not valid JSON") from None


def tag(version):
    return f"localhost/prwatch:{version}"


def layers_of(config, label):
    """The checked layer digests (hex) of an image config that is for linux/arm64 with an ordinary user."""
    if not isinstance(config, dict) or (config.get("os"), config.get("architecture")) != ("linux", "arm64"):
        raise Refused(f"the {label} image is not for linux/arm64")
    settings = config.get("config")
    user = settings.get("User") if isinstance(settings, dict) else None
    if not isinstance(user, str) or not USER.fullmatch(user):
        raise Refused(f"the {label} image has no ordinary numeric user")
    rootfs = config.get("rootfs")
    layers = rootfs.get("diff_ids") if isinstance(rootfs, dict) else None
    if not isinstance(layers, list) or not all(isinstance(x, str) and DIFF_ID.fullmatch(x) for x in layers):
        raise Refused(f"the {label} image has no valid list of layers")
    if len(layers) < 2 or len(set(layers)) != len(layers):
        raise Refused(f"the {label} image has too few layers or one twice")
    return [layer[len("sha256:"):] for layer in layers]


def header(name, size):
    """The one header a member of this name and size has."""
    info = tarfile.TarInfo(name)
    info.size = size
    info.mode = 0o644
    return info.tobuf(tarfile.USTAR_FORMAT)


def padding(size):
    return -size % BLOCK


def manifest_of(version, config_name, layers):
    entry = {"Config": config_name, "RepoTags": [tag(version)], "Layers": [layer + ".tar" for layer in layers]}
    return json.dumps([entry], separators=(",", ":")).encode("ascii")


def copy_hashed(source, target, limit, what):
    """Copies a stream to target (or nowhere) and returns its SHA-256 and size."""
    digest = hashlib.sha256()
    size = 0
    while True:
        data = source.read(CHUNK)
        if not data:
            return digest.hexdigest(), size
        size += len(data)
        if size > limit:
            raise Refused(f"{what} is too large")
        digest.update(data)
        if target is not None:
            target.write(data)


# pack


def member_stream(archive, name):
    """The bytes of one regular file in what Docker saved; a link is refused."""
    if not isinstance(name, str):
        raise Refused("the saved image has no valid manifest.json")
    try:
        member = archive.getmember(name)
    except KeyError:
        raise Refused("the saved image misses a file that it names") from None
    if not member.isreg():
        raise Refused("the saved image has a file that is not a regular one")
    return archive.extractfile(member)


def saved_layer(archive, name, expected, path):
    """Writes one saved layer uncompressed to path; its SHA-256 must be the one the config names."""
    with member_stream(archive, name) as stream:
        zipped = stream.read(2) == b"\x1f\x8b"
        stream.seek(0)
        with open(path, "wb") as target:
            source = gzip.GzipFile(fileobj=stream) if zipped else stream
            actual, size = copy_hashed(source, target, MAX_LAYER, "a saved layer")
    if actual != expected:
        raise Refused("a saved layer does not match its digest")
    return size


def pack(version, saved_path, base_path, output_path):
    with open(base_path, "rb") as file:
        base = parse(file.read(MAX_CONFIG), "the base's list of layers")
    with tarfile.open(saved_path, mode="r:") as archive, tempfile.TemporaryDirectory() as work:
        manifest = parse(member_stream(archive, "manifest.json").read(MAX_CONFIG), "the saved manifest.json")
        if not isinstance(manifest, list) or len(manifest) != 1 or not isinstance(manifest[0], dict):
            raise Refused("the saved file does not hold exactly one image")
        if manifest[0].get("RepoTags") != [tag(version)]:
            raise Refused("the saved image has another name")
        config = member_stream(archive, manifest[0].get("Config")).read(MAX_CONFIG + 1)
        if len(config) > MAX_CONFIG:
            raise Refused("the saved image config is too large")
        layers = layers_of(parse(config, "the saved image config"), "saved")
        if not isinstance(base, list) or not base or ["sha256:" + layer for layer in layers[:-1]] != base:
            raise Refused("the image is not the pinned base plus exactly one layer")
        names = manifest[0].get("Layers")
        if not isinstance(names, list) or len(names) != len(layers):
            raise Refused("the saved image has another number of layers than its config")

        config_name = hashlib.sha256(config).hexdigest() + ".json"
        manifest_bytes = manifest_of(version, config_name, layers)
        # Only a complete file gets the output's name.
        packed = os.path.join(work, "packed")
        with open(packed, "wb") as file, \
                gzip.GzipFile(filename="", mode="wb", compresslevel=6, fileobj=file, mtime=0) as target:
            target.write(header(config_name, len(config)) + config + bytes(padding(len(config))))
            for name, layer in zip(names, layers):
                path = os.path.join(work, "layer")
                size = saved_layer(archive, name, layer, path)
                target.write(header(layer + ".tar", size))
                with open(path, "rb") as source:
                    copy_hashed(source, target, MAX_LAYER, "a saved layer")
                target.write(bytes(padding(size)))
            target.write(header("manifest.json", len(manifest_bytes)) + manifest_bytes)
            target.write(bytes(padding(len(manifest_bytes))) + bytes(2 * BLOCK))
        shutil.move(packed, output_path)


# compare


class Part:
    """The next size bytes of a stream as a stream of its own."""

    def __init__(self, stream, size):
        self.stream = stream
        self.left = size

    def read(self, count):
        data = self.stream.read(min(count, self.left))
        if not data and self.left:
            raise EOFError
        self.left -= len(data)
        return data


def next_member(stream, label, limit, target, name=None):
    """Reads one member with exactly the header pack writes; returns its name, SHA-256 and size."""
    block = stream.read(BLOCK)
    try:
        info = tarfile.TarInfo.frombuf(block, "ascii", "strict")
        same = block == header(info.name, info.size)
    except (tarfile.TarError, ValueError):
        same = False
    if not same or (name is not None and info.name != name):
        raise Refused(f"the {label} file has an unexpected member or header")
    digest, size = copy_hashed(Part(stream, info.size), target, limit, f"a member of the {label} file")
    if stream.read(padding(size)) != bytes(padding(size)):
        raise Refused(f"the {label} file has bytes between its members")
    return info.name, digest, size


def read_packed(path, version, label, layer_path):
    """Checks a packed file and returns its parsed config; the last layer goes to layer_path."""
    try:
        with gzip.open(path, "rb") as stream:
            config_path = layer_path + ".config"
            with open(config_path, "wb") as target:
                config_name, digest, _ = next_member(stream, label, MAX_CONFIG, target)
            if config_name != digest + ".json":
                raise Refused(f"the {label} image config does not match its digest")
            with open(config_path, "rb") as file:
                config = parse(file.read(), f"the {label} image config")
            layers = layers_of(config, label)
            for layer in layers:
                with open(layer_path, "wb") as target:
                    _, digest, _ = next_member(
                        stream, label, MAX_LAYER, target if layer == layers[-1] else None, layer + ".tar")
                if digest != layer:
                    raise Refused(f"a layer of the {label} image does not match its digest")
            expected = hashlib.sha256(manifest_of(version, config_name, layers)).hexdigest()
            _, digest, _ = next_member(stream, label, MAX_CONFIG, None, "manifest.json")
            if digest != expected:
                raise Refused(f"the {label} manifest.json is not the expected one")
            if stream.read(2 * BLOCK + 1) != bytes(2 * BLOCK):
                raise Refused(f"the {label} file does not end after its last member")
            return config
    except READ_ERRORS:
        raise Refused(f"cannot read the {label} file") from None


def without_times(config, label):
    """The config with the creation times and the last layer's digest replaced, as canonical text."""

    def timeless(node):
        if "created" in node:
            if not isinstance(node["created"], str) or not CREATED.fullmatch(node["created"]):
                raise Refused(f"the {label} image config has a malformed creation time")
            node["created"] = ""

    timeless(config)
    history = config.get("history")
    if isinstance(history, list):
        for entry in history:
            if isinstance(entry, dict):
                timeless(entry)
    config["rootfs"]["diff_ids"][-1] = ""
    return json.dumps(config, ensure_ascii=True, sort_keys=True, separators=(",", ":"))


def octal(field, what):
    """A number field of octal digits or empty, which is 0; no other form (base 256, a sign, a space before it)."""
    if not OCTAL.fullmatch(field):
        raise Refused(what)
    return int(field.rstrip(b" \0") or b"0", 8)


def pax_records(data, what):
    """The records of a member's own extended header, each key an allowed one and given once."""
    records = {}
    while data:
        length = PAX_LENGTH.match(data)
        size = int(length.group(1)) if length else 0
        key, equals, value = data[length.end():size - 1].partition(b"=") if length else (b"", b"", b"")
        if size > len(data) or data[size - 1:size] != b"\n" or not equals or not value or b"\0" in value:
            raise Refused(what)
        if key not in PAX_KEYS + PAX_TIMES or key in records:
            raise Refused(what)
        if key in PAX_TIMES and not PAX_TIME.fullmatch(value):
            raise Refused(what)
        records[key] = value
        data = data[size:]
    return records


def raw_members(path, label):
    """The headers of a layer as they stand in the file, by member name, without their times.

    tarfile, which compare-release.py uses, and Docker's own reader (Go) can take different names, sizes or members
    from one file, for example after a global extended header. So only plain files and folders are accepted, each with
    at most one extended header of its own, in the form that both read alike. Nothing but zeros may be between the
    members and after the last one.
    """
    what = f"the last layer of the {label} image has a member or header in an unexpected form"
    found = {}
    extended = None
    with open(path, "rb") as file:
        while True:
            block = file.read(BLOCK)
            if not block.strip(b"\0"):
                break
            if len(block) != BLOCK or block[257:265] != b"ustar\x0000" or block[500:] != bytes(12):
                raise Refused(what)
            if octal(block[148:156], what) != sum(block[:148]) + 8 * ord(" ") + sum(block[156:]):
                raise Refused(what)
            for start, end in ((100, 108), (108, 116), (116, 124), (136, 148)):
                octal(block[start:end], what)
            size = octal(block[124:136], what)
            kind = block[156:157]
            # Without the time and the checksum, which covers the time.
            fields = (block[:136], block[156:])
            if kind == b"x" and extended is None and size <= MAX_PAX:
                data = file.read(size)
                if len(data) != size:
                    raise Refused(what)
                records = pax_records(data, what)
                # The size of this header follows from its records, and the times may have another length.
                extended = (block[:124], block[156:], {k: v for k, v in records.items() if k not in PAX_TIMES})
            elif kind == b"0" or (kind == b"5" and size == 0):
                name = block[:100].split(b"\0")[0]
                prefix = block[345:500].split(b"\0")[0]
                if prefix:
                    name = prefix + b"/" + name
                if extended is not None:
                    name = extended[2].get(b"path", name)
                if not name or name in found:
                    raise Refused(what)
                found[name] = (fields, extended)
                extended = None
                copy_hashed(Part(file, size), None, MAX_LAYER, what)
            else:
                raise Refused(what)
            if file.read(padding(size)) != bytes(padding(size)):
                raise Refused(what)
        if extended is not None:
            raise Refused(what)
        while block:
            if block.strip(b"\0"):
                raise Refused(f"the last layer of the {label} image has bytes after its last member")
            block = file.read(CHUNK)
    return found


def zipped(path):
    """compare-release.py reads .tar.gz files."""
    with open(path, "rb") as source, gzip.open(path + ".gz", "wb", compresslevel=1) as target:
        copy_hashed(source, target, MAX_LAYER, "a layer")
    return path + ".gz"


def compare(version, built_path, downloaded_path):
    with tempfile.TemporaryDirectory() as work:
        built_layer = os.path.join(work, "built")
        downloaded_layer = os.path.join(work, "downloaded")
        built = read_packed(built_path, version, "built", built_layer)
        downloaded = read_packed(downloaded_path, version, "downloaded", downloaded_layer)
        built_ids = built["rootfs"]["diff_ids"]
        downloaded_ids = downloaded["rootfs"]["diff_ids"]
        if len(built_ids) != len(downloaded_ids):
            raise Refused("the images have a different number of layers")
        if built_ids[:-1] != downloaded_ids[:-1]:
            raise Refused("the images have different base layers")
        if without_times(built, "built") != without_times(downloaded, "downloaded"):
            raise Refused("the image configs differ")
        # Before compare-release.py, which sees a layer only through tarfile.
        built_members = raw_members(built_layer, "built")
        downloaded_members = raw_members(downloaded_layer, "downloaded")
        script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "compare-release.py")
        result = subprocess.run(
            [sys.executable, "-I", script, zipped(built_layer), zipped(downloaded_layer)], check=False)
        if result.returncode != 0:
            raise Refused("the last layers of the images differ")
        if built_members != downloaded_members:
            raise Refused("the last layers of the images differ in an owner, an attribute or another header field")


def main(argv):
    try:
        if len(argv) == 6 and argv[1] == "pack":
            pack(*argv[2:])
        elif len(argv) == 5 and argv[1] == "compare":
            compare(*argv[2:])
        else:
            print("usage: container-image.py pack <version> <saved.tar> <base.json> <output.tar.gz>\n"
                  "       container-image.py compare <version> <built.tar.gz> <downloaded.tar.gz>", file=sys.stderr)
            return 2
    except Refused as error:
        print(str(error), file=sys.stderr)
        return 1
    except READ_ERRORS:
        print("cannot read or write an image file", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
