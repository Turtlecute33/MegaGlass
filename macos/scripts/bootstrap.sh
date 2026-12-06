#!/bin/zsh
# Fetches the MEGA SDK at a pinned commit and the ICU headers that it needs.
set -euo pipefail

SDK_REPO="https://github.com/meganz/sdk.git"
SDK_COMMIT="7e4519cc1d8c42312444482766b761c899894e6f" # v10.21.0

ROOT="${0:A:h:h}"
VENDOR="$ROOT/Vendor"
SDK_DIR="$VENDOR/mega-sdk"
ICU_DIR="$VENDOR/icu/include"

mkdir -p "$VENDOR"

if [[ ! -d "$SDK_DIR/.git" ]]; then
  git init -q "$SDK_DIR"
  git -C "$SDK_DIR" remote add origin "$SDK_REPO"
fi
if [[ "$(git -C "$SDK_DIR" rev-parse -q --verify HEAD 2>/dev/null || true)" != "$SDK_COMMIT" ]]; then
  # The checkout overwrites local edits: they go to the git stash of the SDK first.
  if git -C "$SDK_DIR" rev-parse -q --verify HEAD >/dev/null; then
    git -C "$SDK_DIR" stash push -q --include-untracked -m "bootstrap.sh $(date +%F-%T)" || {
      print -u2 "Could not save the local edits of Vendor/mega-sdk. Nothing was changed."
      exit 1
    }
  fi
  print "Fetching MEGA SDK ${SDK_COMMIT:0:10}"
  git -C "$SDK_DIR" fetch -q --depth 1 origin "$SDK_COMMIT"
  git -C "$SDK_DIR" checkout -q -f FETCH_HEAD
fi

# Local patches (see patches/). The work tree must be the pinned commit with exactly these
# patches: an old patch or a local edit is reset, and the edits go to the git stash of the SDK.
# The trees are compared in a temporary index.
PATCHES=("$ROOT"/patches/mega-sdk-*.patch(N))
# Finder makes .DS_Store files; they are not local edits.
mkdir -p "$SDK_DIR/.git/info"
grep -qxF .DS_Store "$SDK_DIR/.git/info/exclude" 2>/dev/null || print .DS_Store >> "$SDK_DIR/.git/info/exclude"
export GIT_INDEX_FILE="$SDK_DIR/.git/megaglass-index"
rm -f "$GIT_INDEX_FILE"
git -C "$SDK_DIR" read-tree HEAD
for patch in $PATCHES; do
  git -C "$SDK_DIR" apply --cached "$patch" || { print -u2 "Patch does not apply: $patch"; exit 1 }
done
EXPECTED_TREE=$(git -C "$SDK_DIR" write-tree)
cp "$SDK_DIR/.git/index" "$GIT_INDEX_FILE"
git -C "$SDK_DIR" add -A
WORK_TREE=$(git -C "$SDK_DIR" write-tree)
rm -f "$GIT_INDEX_FILE"
unset GIT_INDEX_FILE
if [[ "$WORK_TREE" != "$EXPECTED_TREE" ]]; then
  if ! git -C "$SDK_DIR" stash push -q --include-untracked -m "bootstrap.sh $(date +%F-%T)"; then
    print -u2 "Could not save the local edits of Vendor/mega-sdk. Nothing was reset."
    exit 1
  fi
  print "Reset MEGA SDK to ${SDK_COMMIT:0:10} with patches/. Local edits moved to: git -C Vendor/mega-sdk stash list"
  git -C "$SDK_DIR" reset -q --hard
  git -C "$SDK_DIR" clean -q -fd
  for patch in $PATCHES; do git -C "$SDK_DIR" apply "$patch"; done
fi

# The SDK uses the ICU C++ collator. macOS ships libicucore without those headers,
# so the headers come from Homebrew. The major version must match the system ICU.
SYS_ICU_MAJOR=$(awk '/define U_ICU_VERSION_MAJOR_NUM/ {print $3}' "$(xcrun --show-sdk-path)/usr/include/unicode/uvernum.h")
if [[ ! -f "$ICU_DIR/unicode/coll.h" ]]; then
  ICU_PREFIX="$(brew --prefix "icu4c@$SYS_ICU_MAJOR" 2>/dev/null || true)"
  if [[ ! -f "$ICU_PREFIX/include/unicode/coll.h" ]]; then
    print -u2 "ICU $SYS_ICU_MAJOR headers not found. Run: brew install icu4c@$SYS_ICU_MAJOR"
    exit 1
  fi
  mkdir -p "$ICU_DIR"
  cp -R "$ICU_PREFIX/include/unicode" "$ICU_DIR/"
fi
HDR_ICU_MAJOR=$(awk '/define U_ICU_VERSION_MAJOR_NUM/ {print $3}' "$ICU_DIR/unicode/uvernum.h")
if [[ "$HDR_ICU_MAJOR" != "$SYS_ICU_MAJOR" ]]; then
  print -u2 "ICU header version $HDR_ICU_MAJOR does not match system ICU $SYS_ICU_MAJOR."
  print -u2 "Delete $VENDOR/icu and run this script again."
  exit 1
fi

cmake -DSDK_DIR="$SDK_DIR" -DOUT_DIR="$VENDOR/config" -P "$ROOT/scripts/macos-config.cmake"

# SQLite3 Multiple Ciphers: SQLite with page encryption. The app lock encrypts the SDK
# databases with it (the SQLite of macOS has no encryption). The release file is pinned by its
# SHA-256; the package builds the one C file.
MC_VERSION="2.7.1"
MC_SQLITE="3.54.1"
MC_SHA256="d6bc59678e015c5ac6d3ec5d7b657c351230b36c8052b185e446c9d52ba01af0"
MC_DIR="$VENDOR/sqlite3mc"
if [[ ! -f "$MC_DIR/PIN" || "$(<"$MC_DIR/PIN")" != "$MC_SHA256" ]]; then
  print "Fetching SQLite3 Multiple Ciphers $MC_VERSION"
  MC_TMP="$(mktemp -d)"
  curl -fsSL --proto '=https' --tlsv1.2 -o "$MC_TMP/sqlite3mc.zip" \
    "https://github.com/utelle/SQLite3MultipleCiphers/releases/download/v$MC_VERSION/sqlite3mc-$MC_VERSION-sqlite-$MC_SQLITE-amalgamation.zip"
  if [[ "$(shasum -a 256 "$MC_TMP/sqlite3mc.zip" | cut -d' ' -f1)" != "$MC_SHA256" ]]; then
    rm -rf "$MC_TMP"
    print -u2 "SQLite3 Multiple Ciphers $MC_VERSION: the download does not match the pinned SHA-256."
    exit 1
  fi
  unzip -q -j "$MC_TMP/sqlite3mc.zip" sqlite3mc_amalgamation.c sqlite3.h -d "$MC_TMP/files"
  rm -rf "$MC_DIR"
  mkdir -p "$MC_DIR/include"
  mv "$MC_TMP/files/sqlite3mc_amalgamation.c" "$MC_DIR/"
  mv "$MC_TMP/files/sqlite3.h" "$MC_DIR/include/"
  print -r -- "$MC_SHA256" > "$MC_DIR/PIN"
  rm -rf "$MC_TMP"
fi

print "Vendor ready: MEGA SDK ${SDK_COMMIT:0:10}, ICU $SYS_ICU_MAJOR headers, SQLite3 Multiple Ciphers $MC_VERSION"
