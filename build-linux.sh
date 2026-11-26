#!/usr/bin/env bash
set -euo pipefail

# Builds the Paneless Linux AppImage and portable .tar.gz into ./releases with Velopack.
# The version comes from <Version> in src/Paneless.App/Paneless.App.csproj.
# scrcpy is downloaded once from its official GitHub release and checked against a pinned SHA-256.

RID="${1:-linux-x64}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"

export DOTNET_NOLOGO=1
export DOTNET_CLI_TELEMETRY_OPTOUT=1
if ! command -v dotnet >/dev/null 2>&1 && [ -x "$HOME/.dotnet/dotnet" ]; then
    export PATH="$HOME/.dotnet:$PATH"
fi

# --- scrcpy to bundle (update all three together)
SCRCPY_VERSION="5.0.1"
SCRCPY_URL="https://github.com/Genymobile/scrcpy/releases/download/v${SCRCPY_VERSION}/scrcpy-linux-x86_64-v${SCRCPY_VERSION}.tar.gz"
SCRCPY_SHA256="9f969d30cc574816077edecda65719c1c70b0aee1df1ba5fa00779ac07b8fd6e"

CSPROJ="$ROOT/src/Paneless.App/Paneless.App.csproj"
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$CSPROJ" | head -n1 | tr -d '[:space:]')"
if [ -z "$VERSION" ]; then
    echo "No <Version> in Paneless.App.csproj" >&2
    exit 1
fi
AUTHORS="$(sed -n 's:.*<Authors>\(.*\)</Authors>.*:\1:p' "$CSPROJ" | head -n1 | xargs)"
if [ -z "$AUTHORS" ]; then
    AUTHORS="Paneless"
fi
echo "Paneless $VERSION ($RID)"

CACHE="$ROOT/build-cache"
mkdir -p "$CACHE"
TARBALL="$CACHE/scrcpy-linux-x86_64-v${SCRCPY_VERSION}.tar.gz"
if [ ! -f "$TARBALL" ]; then
    echo "Downloading scrcpy $SCRCPY_VERSION"
    curl -fsSL "$SCRCPY_URL" -o "$TARBALL"
fi
HASH="$(sha256sum "$TARBALL" | awk '{print tolower($1)}')"
if [ "$HASH" != "$SCRCPY_SHA256" ]; then
    rm -f "$TARBALL"
    echo "scrcpy download doesn't match the pinned SHA-256 ($HASH). Not using it." >&2
    exit 1
fi

# --- self-contained publish: the installed app needs no .NET on the PC
PUBLISH="$CACHE/publish-$RID"
rm -rf "$PUBLISH"
dotnet publish "$CSPROJ" -c Release -r "$RID" --self-contained true -o "$PUBLISH" -nologo -v q

# --- bundle scrcpy (with its server, adb, and licence) in a scrcpy/ subfolder
mkdir -p "$PUBLISH/scrcpy"
tar -xzf "$TARBALL" -C "$PUBLISH/scrcpy" --strip-components=1
chmod +x "$PUBLISH/scrcpy/scrcpy" "$PUBLISH/scrcpy/adb" 2>/dev/null || true

# --- portable tarball (fallback for systems without FUSE)
OUT="$ROOT/releases"
mkdir -p "$OUT"
STAGE="$CACHE/portable-$RID"
rm -rf "$STAGE"
mkdir -p "$STAGE"
cp -a "$PUBLISH" "$STAGE/Paneless"
PORTABLE_TAR="$OUT/Paneless-${VERSION}-${RID}.tar.gz"
tar -C "$STAGE" -czf "$PORTABLE_TAR" Paneless
rm -rf "$STAGE"

# --- AppImage + Velopack update feed
# Drop any earlier local build of this version first (Velopack refuses to pack an equal version).
FEED="$OUT/releases.linux.json"
if [ -f "$FEED" ] && command -v python3 >/dev/null 2>&1; then
    python3 - "$FEED" "$OUT" "$VERSION" <<'PY'
import json, os, sys
feed, out, ver = sys.argv[1:4]
with open(feed, "r", encoding="utf-8") as f:
    data = json.load(f)
assets = data.get("Assets", [])
same = [a for a in assets if a.get("Version") == ver]
if same:
    print(f"Replacing the earlier Linux build of {ver}")
    for a in same:
        p = os.path.join(out, a.get("FileName", ""))
        if os.path.isfile(p):
            os.remove(p)
    kept = [a for a in assets if a.get("Version") != ver]
    if kept:
        data["Assets"] = kept
        with open(feed, "w", encoding="utf-8") as f:
            json.dump(data, f)
    else:
        os.remove(feed)
PY
fi

dotnet tool restore >/dev/null
dotnet vpk pack \
    --packId PanelessApp \
    --channel linux \
    --packVersion "$VERSION" \
    --runtime "$RID" \
    --packDir "$PUBLISH" \
    --mainExe Paneless \
    --packTitle Paneless \
    --packAuthors "$AUTHORS" \
    --icon "$ROOT/Paneless.png" \
    --categories Utility \
    --outputDir "$OUT"

ls -lh "$OUT" | grep -E "Paneless|releases\.linux\.json" || true
