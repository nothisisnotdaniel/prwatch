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
- the last layer, whole, must pass compare-release.py (next to this script), which allows only the Last-Modified values
  in PRWatch.staticwebassets.endpoints.json to differ;
- its members must also have the same owners and extended attributes, which compare-release.py doesn't read.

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
# Extended headers that hold only times or what tarfile already gives as the member's name and size.
IGNORED_HEADERS = ("path", "size", "mtime", "atime", "ctime")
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


def owners(path, label):
    """Owner and extended headers of each member of a layer; nothing but zeros may follow the last one."""
    found = {}
    end = 0
    try:
        with tarfile.open(path, mode="r:") as archive:
            for member in archive:
                extra = {k: v for k, v in member.pax_headers.items() if k not in IGNORED_HEADERS}
                found[member.name.rstrip("/")] = (member.uid, member.gid, member.uname, member.gname, extra)
                end = member.offset_data + member.size + padding(member.size)
        with open(path, "rb") as file:
            file.seek(end)
            while True:
                data = file.read(CHUNK)
                if not data:
                    return found
                if data.count(0) != len(data):
                    raise Refused(f"the last layer of the {label} image has bytes after its last member")
    except READ_ERRORS:
        raise Refused(f"cannot read the last layer of the {label} image") from None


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
        script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "compare-release.py")
        result = subprocess.run(
            [sys.executable, "-I", script, zipped(built_layer), zipped(downloaded_layer)], check=False)
        if result.returncode != 0:
            raise Refused("the last layers of the images differ")
        if owners(built_layer, "built") != owners(downloaded_layer, "downloaded"):
            raise Refused("the last layers of the images differ in an owner or an extended attribute")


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
