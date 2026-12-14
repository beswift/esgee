#!/bin/bash
# Xcode build phase "Bundle esgee-node" (mac/project.yml postBuildScripts).
#
# Publishes the C# headless node (src/Esgee.Node) for this Mac and puts it in
# esgee.app/Contents/Helpers, where AgentLink.swift finds it. On a Mac it is
# the MCP server Claude Code and Codex launch (`esgee-node mcp`: latest
# captures, OCR search, capture images across the mesh) and the code behind
# the menu's "Connect my agents" (`esgee-node agents --json`, Core's
# AgentSetup) — see docs/INTEGRATIONS.md "Macs".
#
# Self-contained single file: the .NET runtime rides inside, nothing to
# install on the user's Mac (~81 MB on disk). NOT compressed
# (EnableCompressionInSingleFile): on osx-arm64 .NET 10.0.8 a compressed
# bundle intermittently dies with System.AccessViolationException in
# Task.TrySetResult while reading a child process's output — 8 of 35
# `agents connect` runs on blackbook, with Microsoft's and Homebrew's runtime
# alike, hardened or not; uncompressed, 0 of 90. libe_sqlite3.dylib and
# libSkiaSharp.dylib sit beside it, the way the linux-x64 release ships.
#
# No .NET SDK on the build machine is a warning, not a failed build: the app
# then has no helper and shows the menu item disabled.
set -euo pipefail

DOTNET="$(command -v dotnet || true)"
for candidate in /usr/local/share/dotnet/dotnet "$HOME/.dotnet/dotnet" /opt/homebrew/bin/dotnet; do
    [ -n "$DOTNET" ] && break
    [ -x "$candidate" ] && DOTNET="$candidate"
done
if [ -z "$DOTNET" ]; then
    echo "warning: .NET SDK (10+) not found; esgee-node not bundled - Connect my agents is unavailable in this build"
    exit 0
fi

# One architecture per helper: a .NET single-file bundle can't be lipo'd.
# arm64 whenever the build includes it (every Apple Silicon Mac), x86_64 only
# for an Intel-only build.
case " ${ARCHS:-$(uname -m)} " in
    *" arm64 "*) RID=osx-arm64 ;;
    *) RID=osx-x64 ;;
esac

# Physical, normalized path: handed "$SRCROOT/../src/…" (a `..`, and /tmp is
# a symlink on macOS) NuGet keys the node and Core under different spellings
# of the same path, Core's packages never reach the node's restore graph, and
# the compile fails on Microsoft.Data.Sqlite.
NODE_PROJECT="$(cd "$SRCROOT/../src/Esgee.Node" && pwd -P)/Esgee.Node.csproj"
STAGE="$DERIVED_FILE_DIR/esgee-node-$RID"
HELPERS="$TARGET_BUILD_DIR/$CONTENTS_FOLDER_PATH/Helpers"

# NetCoreTargetingPackRoot -> an empty folder forces Microsoft's runtime
# packs from NuGet. Without it a source-built SDK (Homebrew's `dotnet`) uses
# its own packs, whose host links /opt/homebrew/opt/brotli: a helper that
# runs only on Macs with that Homebrew formula, and not at all under the
# hardened runtime. AllowMissingPrunePackageData: the same SDKs ship no
# prune data for the NuGet packs; it only trims the restore graph.
#
# env -i: Xcode exports every build setting into this script's environment,
# and MSBuild reads environment variables as properties, case-insensitively —
# TARGETNAME=esgee alone renames the assemblies and the publish fails with
# nonsense (missing Microsoft.Data, internals not visible). The SDK gets only
# what it needs.
mkdir -p "$STAGE/no-packs"
env -i HOME="$HOME" USER="${USER:-}" TMPDIR="${TMPDIR:-/tmp}" PATH="/usr/bin:/bin:/usr/sbin:/sbin" \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    "$DOTNET" publish "$NODE_PROJECT" -c Release -r "$RID" --self-contained true \
    -p:PublishSingleFile=true -p:DebugType=none \
    -p:NetCoreTargetingPackRoot="$STAGE/no-packs" -p:AllowMissingPrunePackageData=true \
    -p:Version="${MARKETING_VERSION:-0.0.0}" \
    --nologo -v quiet -o "$STAGE/out"

# libSkiaSharp.dylib (the node's image codec) comes universal, 16 MB; keep
# only this helper's architecture.
case "$RID" in osx-arm64) ARCH=arm64 ;; *) ARCH=x86_64 ;; esac
lipo "$STAGE/out/libSkiaSharp.dylib" -thin "$ARCH" -output "$STAGE/libSkiaSharp.dylib" 2>/dev/null \
    || cp -f "$STAGE/out/libSkiaSharp.dylib" "$STAGE/libSkiaSharp.dylib"
SHIP=("$STAGE/out/esgee-node" "$STAGE/out/libe_sqlite3.dylib" "$STAGE/libSkiaSharp.dylib")

# Belt and braces for the above: anything outside the OS is a helper that
# works on this Mac only. A dylib lists its own install name first
# (libe_sqlite3's is "./bin/e_sqlite3/..."), so that line is skipped.
: > "$STAGE/foreign-libs.txt"
for f in "${SHIP[@]}"; do
    self="$(otool -D "$f" | tail -n +2)"
    otool -L "$f" | tail -n +2 \
        | grep -v -e '^[[:space:]]*/usr/lib/' -e '^[[:space:]]*/System/' \
        | grep -v -F -e "${self:-(no install name)} (" \
        | sed "s|^|$(basename "$f"): |" >> "$STAGE/foreign-libs.txt" || true
done
if [ -s "$STAGE/foreign-libs.txt" ]; then
    echo "error: esgee-node links libraries outside macOS:"
    cat "$STAGE/foreign-libs.txt"
    exit 1
fi

mkdir -p "$HELPERS"
cp -f "${SHIP[@]}" "$HELPERS/"

# Signed with the app's identity (ad hoc "-" for local builds) and the
# hardened runtime, as notarization requires; the app's own signature then
# seals Helpers. Entitlements (esgee-node.entitlements): allow-jit — .NET
# compiles to native code at run time and won't start without it — and
# disable-library-validation, so an ad-hoc build (no Team ID to match) can
# load its own dylibs.
IDENTITY="${EXPANDED_CODE_SIGN_IDENTITY:-}"
[ -z "$IDENTITY" ] && IDENTITY="-"
TIMESTAMP="--timestamp=none"
[ "$IDENTITY" != "-" ] && [ "${CONFIGURATION:-}" = "Release" ] && TIMESTAMP="--timestamp"
codesign --force --sign "$IDENTITY" --options runtime $TIMESTAMP "$HELPERS/libe_sqlite3.dylib"
codesign --force --sign "$IDENTITY" --options runtime $TIMESTAMP "$HELPERS/libSkiaSharp.dylib"
codesign --force --sign "$IDENTITY" --options runtime $TIMESTAMP \
    --entitlements "$SRCROOT/Scripts/esgee-node.entitlements" "$HELPERS/esgee-node"

echo "esgee-node ($RID) bundled into $HELPERS"
