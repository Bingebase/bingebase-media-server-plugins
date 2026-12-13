#!/usr/bin/env bash
# Builds the release files of one version into artifacts/release/v<version>/, ready to attach to the
# GitHub release tagged v<version>:
#   bingebase_<version>.zip   the Jellyfin plugin (what the repository manifest points at)
#   manifest.json             the Jellyfin plugin repository manifest (every published version)
#   Bingebase.Emby.dll        the Emby plugin (one file, copied into Emby's plugins folder)
#   bingebase.png             the plugin's picture in Jellyfin's catalog (the manifest's imageUrl
#                             points at the copy in this release; assets/bingebase.png, 1280 x 720)
#   SHA256SUMS                checksums of the four files above
#
# Jellyfin servers read the manifest at https://bingebase.com/jellyfin/manifest.json, which the
# Bingebase website redirects to the manifest.json of the latest release. Each version in it points
# at the zip of its own release, so a zip never moves once published.
#
#   scripts/release.sh [previous manifest.json]
#
# Pass the manifest of the release before (download it from the latest release) to keep the older
# versions listed; without it the manifest lists this version only.
#
# Environment:
#   RELEASE_REPO          required: the GitHub repository the release is published in, <owner>/<name>
#   RELEASE_SOURCE_BASE   where the zips are served, default https://github.com/<repo>/releases/download
#                         (set it for a rehearsal against a local file server)
set -euo pipefail
cd "$(dirname "$0")/.."
PREVIOUS="${1:-}"
REPO="${RELEASE_REPO:?set RELEASE_REPO to <owner>/<name>, the repository the release is published in}"
SOURCE_BASE="${RELEASE_SOURCE_BASE:-https://github.com/${REPO}/releases/download}"

export SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-$(git log -1 --format=%ct)}"
./scripts/build.sh

VERSION=$(sed -n 's:.*<BingebasePluginVersion>\(.*\)</BingebasePluginVersion>.*:\1:p' Directory.Build.props)
OUT="artifacts/release/v${VERSION}"
rm -rf "$OUT" && mkdir -p "$OUT"
cp "artifacts/jellyfin/bingebase_${VERSION}.zip" "$OUT/"
cp artifacts/emby/Bingebase.Emby.dll "$OUT/"
cp assets/bingebase.png "$OUT/"

python3 -I - "$OUT" "$VERSION" "$SOURCE_BASE" "$PREVIOUS" <<'PY'
import hashlib, json, os, re, sys, datetime

out, version, source_base, previous = sys.argv[1:5]
build = open("src/Jellyfin/build.yaml", encoding="utf-8").read()

def field(name):
    match = re.search(r'^' + name + r': "(.*)"$', build, re.M)
    if not match:
        sys.exit("build.yaml has no " + name)
    return match.group(1)

def folded(name):
    match = re.search(r'^' + name + r': >\n((?:  .*\n)+)', build, re.M)
    if not match:
        sys.exit("build.yaml has no " + name)
    return " ".join(line.strip() for line in match.group(1).splitlines())

zip_name = "bingebase_" + version + ".zip"
data = open(out + "/" + zip_name, "rb").read()
entry = {
    "version": version,
    "changelog": field("changelog"),
    "targetAbi": field("targetAbi"),
    "sourceUrl": source_base.rstrip("/") + "/v" + version + "/" + zip_name,
    # Jellyfin checks the zip it downloads against this MD5.
    "checksum": hashlib.md5(data).hexdigest(),
    "timestamp": datetime.datetime.fromtimestamp(int(os.environ["SOURCE_DATE_EPOCH"]), datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
}

versions = []
if previous:
    old = json.load(open(previous, encoding="utf-8"))
    plugin = next((p for p in old if p.get("guid") == field("guid")), None)
    if plugin is None:
        sys.exit("the previous manifest has no plugin with this guid")
    versions = [v for v in plugin.get("versions", []) if v.get("version") != version]

manifest = [{
    "guid": field("guid"),
    "name": field("name"),
    "overview": field("overview"),
    "description": folded("description"),
    "owner": field("owner"),
    "category": field("category"),
    # The picture of this release: a release asset never moves once published.
    "imageUrl": source_base.rstrip("/") + "/v" + version + "/bingebase.png",
    # Newest first, as Jellyfin lists them.
    "versions": [entry] + versions,
}]
with open(out + "/manifest.json", "w", encoding="utf-8") as f:
    json.dump(manifest, f, indent=2)
    f.write("\n")

# Nothing that ships may name the machine it was built on: no home folder in any file, inside the
# zip included, in ASCII / UTF-8 or in UTF-16 (the encoding of .NET string literals).
import io, zipfile
# A home or temp folder at the start of a path; "/Bingebase/Users/{userId}" (an API route) is not one.
pattern = re.compile(r"(?<![A-Za-z0-9_.-])(?:/Users/|/home/|/private/var/|/tmp/)(?!\{)|[A-Za-z]:\\Users\\", re.I)
def leaks(name, blob):
    texts = [blob.decode("latin-1"), blob.decode("utf-16-le", "replace"), blob[1:].decode("utf-16-le", "replace")]
    found = sorted({m.group(0) for t in texts for m in pattern.finditer(t)})
    return [name + ": " + f for f in found]
problems = []
for name in (zip_name, "manifest.json", "Bingebase.Emby.dll", "bingebase.png"):
    blob = open(out + "/" + name, "rb").read()
    problems += leaks(name, blob)
    if name == zip_name:
        with zipfile.ZipFile(io.BytesIO(blob)) as zf:
            for member in zf.namelist():
                problems += leaks(name + "/" + member, zf.read(member))
if problems:
    sys.exit("a release file holds a local path:\n  " + "\n  ".join(problems))

with open(out + "/SHA256SUMS", "w", encoding="utf-8") as f:
    for name in (zip_name, "manifest.json", "Bingebase.Emby.dll", "bingebase.png"):
        f.write(hashlib.sha256(open(out + "/" + name, "rb").read()).hexdigest() + "  " + name + "\n")
PY

echo "Release files in $OUT:"
ls -l "$OUT"
cat "$OUT/SHA256SUMS"
