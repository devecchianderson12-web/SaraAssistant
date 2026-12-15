#!/usr/bin/env bash
# Compila Photino.Native (la ventana con WebKitGTK) sobre Ubuntu 22.04, para que sirva en todo Linux
# con .deb de 2022 en adelante (Debian 12, Ubuntu 22.04+, Mint 21+, antiX 23, MX 23...).
# La que viene en NuGet está compilada en un sistema nuevo y pide glibc 2.38: no arranca en Debian 12.
# Uso: armar-photino.sh <archivo de salida .so>
set -euo pipefail
OUT="$(realpath -m "$1")"
VER=v4.0.22   # la misma versión que trae Photino.NET 4.0.16
W="$(mktemp -d)"
git clone -q --depth 1 --branch "$VER" https://github.com/tryphotino/photino.Native "$W/pn"
docker run --rm -v "$W/pn:/src" -w /src ubuntu:22.04 bash -c '
  set -e
  export DEBIAN_FRONTEND=noninteractive
  apt-get update -qq >/dev/null
  apt-get install -y -qq --no-install-recommends g++ pkg-config libgtk-3-dev libwebkit2gtk-4.1-dev libnotify-dev >/dev/null
  g++ -std=c++2a -O2 -shared -fPIC -static-libstdc++ -static-libgcc -o Photino.Native.so \
    Photino.Native/Photino.Linux.Dialog.cpp Photino.Native/Photino.Linux.cpp Photino.Native/Exports.cpp \
    $(pkg-config --cflags --libs gtk+-3.0 webkit2gtk-4.1 libnotify)
  chown '"$(id -u):$(id -g)"' Photino.Native.so'
mkdir -p "$(dirname "$OUT")"
cp "$W/pn/Photino.Native.so" "$OUT"
# Control: no puede pedir una glibc más nueva que la de Ubuntu 22.04 (2.35).
MAX=$(objdump -T "$OUT" | grep -o 'GLIBC_[0-9.]*' | sort -uV | tail -1)
echo "Photino.Native.so lista (pide hasta $MAX)"
[ "$(printf '%s\n2.35\n' "${MAX#GLIBC_}" | sort -V | tail -1)" = 2.35 ] || { echo "pide una glibc demasiado nueva" >&2; exit 1; }
