#!/usr/bin/env bash
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

set -euo pipefail

work=$1
runtime=$2
prefix=${MINGW_PREFIX:?Run from a native MSYS2 toolchain shell.}
packages=${MINGW_PACKAGE_PREFIX:?MSYS2 package prefix is required.}
version=2.1.2
source_sha=fd905380691ac65ea5a93779e8214941829e3d6e038d5edff9eac5fd74cbed02

for attempt in 1 2 3; do
  if pacman --noconfirm --needed -S "$packages-cmake" "$packages-cjson" "$packages-argon2" \
      "$packages-openssl" "$packages-sqlite3"; then break; fi
  if [[ "$attempt" == 3 ]]; then exit 1; fi
  sleep "$((attempt * 5))"
done

mkdir "$work"
archive="$work/mosquitto.tar.gz"
curl --fail --silent --show-error --location --proto '=https' --proto-redir '=https' \
  --max-time 120 --retry 3 "https://mosquitto.org/files/source/mosquitto-$version.tar.gz" --output "$archive"
printf '%s  %s\n' "$source_sha" "$archive" | sha256sum --check
tar -xzf "$archive" -C "$work"

# Mosquitto names its Windows pthread target after PThreads4W. MSYS2 supplies winpthreads instead.
mkdir "$work/cmake"
cat > "$work/cmake/FindPThreads4W.cmake" <<'CMAKE'
find_library(WINPTHREAD_LIBRARY NAMES winpthread REQUIRED)
add_library(PThreads4W::PThreads4W UNKNOWN IMPORTED)
set_target_properties(PThreads4W::PThreads4W PROPERTIES IMPORTED_LOCATION "${WINPTHREAD_LIBRARY}")
set(PThreads4W_FOUND ON)
CMAKE

cmake -S "$(cygpath -m "$work/mosquitto-$version")" -B "$(cygpath -m "$work/build")" -G Ninja \
  -DCMAKE_BUILD_TYPE=Release "-DCMAKE_MODULE_PATH=$(cygpath -m "$work/cmake")" \
  -DCMAKE_C_FLAGS=-Wno-error=incompatible-pointer-types \
  -DWITH_TESTS=OFF -DWITH_DOCS=OFF -DWITH_CTRL_SHELL=OFF -DWITH_WEBSOCKETS=OFF -DWITH_LTO=OFF
cmake --build "$(cygpath -m "$work/build")" --parallel 2 --target mosquitto mosquitto_passwd
mkdir -p "$runtime/bin"
cp "$work/build/src/mosquitto.exe" "$work/build/apps/mosquitto_passwd/mosquitto_passwd.exe" "$runtime/bin/"
find "$work/build" -name '*.dll' -type f -exec cp '{}' "$runtime/bin/" ';'
for package in cjson argon2 openssl libwinpthread sqlite3; do
  pacman -Ql "$packages-$package" | awk -v prefix="$prefix/bin/" 'index($2, prefix) == 1 && $2 ~ /\.dll$/ {print $2}' |
    while IFS= read -r library; do cp "$library" "$runtime/bin/"; done
done

version_output=$("$runtime/bin/mosquitto.exe" -h)
if [[ "$version_output" != "mosquitto version $version"* ]]; then
  echo 'The bundled MQTT broker did not report the pinned version.' >&2
  exit 1
fi
"$runtime/bin/mosquitto_passwd.exe" -b -c "$(cygpath -w "$work/passwords")" fixture "$(openssl rand -hex 16)"
test -s "$work/passwords"
printf 'mosquitto-version=%s\nmosquitto-source-sha256=%s\n' "$version" "$source_sha"
