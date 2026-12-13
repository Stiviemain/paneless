#!/usr/bin/env bash
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

sdk="${1:-${ANDROID_HOME:-${ANDROID_SDK_ROOT:-$HOME/Android/Sdk}}}"
if [[ -z "$sdk" || ! -d "$sdk" ]]; then
  echo "Android SDK not found (set ANDROID_HOME or ANDROID_SDK_ROOT)." >&2
  exit 1
fi

platform_dir="$(find "$sdk/platforms" -mindepth 1 -maxdepth 1 -type d | sort -V | tail -n 1)"
build_tools_dir="$(find "$sdk/build-tools" -mindepth 1 -maxdepth 1 -type d | sort -V | tail -n 1)"
android_jar="$platform_dir/android.jar"
d8_bin="$build_tools_dir/d8"

if [[ ! -f "$android_jar" || ! -x "$d8_bin" ]]; then
  echo "Missing android.jar ($android_jar) or d8 ($d8_bin)." >&2
  exit 1
fi

if [[ -n "${JAVA_HOME:-}" && -x "$JAVA_HOME/bin/javac" ]]; then
  javac_bin="$JAVA_HOME/bin/javac"
else
  javac_bin="$(command -v javac)"
fi

out="$here/out"
rm -rf "$out"
mkdir -p "$out/classes"
trap 'rm -rf "$out"' EXIT

mapfile -t sources < <(find "$here/src" -type f -name '*.java' | sort)
"$javac_bin" --release 11 -nowarn -classpath "$android_jar" -d "$out/classes" "${sources[@]}"

mapfile -t classes < <(find "$out/classes" -type f -name '*.class' | sort)
"$d8_bin" --release --min-api 26 --lib "$android_jar" --output "$out/paneless-helper.jar" "${classes[@]}"

target="$here/../../src/Paneless.Core/Assets/paneless-helper.jar"
mkdir -p "$(dirname "$target")"
cp -f "$out/paneless-helper.jar" "$target"

bytes="$(wc -c < "$target")"
echo "Built $(cd "$(dirname "$target")" && pwd)/$(basename "$target") (${bytes} bytes) with $(basename "$platform_dir"), build-tools $(basename "$build_tools_dir")"
