#!/bin/bash
# Developer/release preparation only. The desktop GUI does not execute Docker.
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
export SOURCE_DATE_EPOCH=0
out=/out
runtime=(locales ca-certificates libgtk-3-0 libglib2.0-0 libwebkit2gtk-4.0-37
  fonts-liberation fontconfig libfontconfig1 libodbc2 libgsf-1-114 libsm6
  libglu1-mesa libxtst6 dbus-x11 iproute2 xvfb xkb-data libimlib2
  libxcomposite1 libxfixes3 libxinerama1 cabextract)
mkdir -p "$out/02_SystemPackages" "$out/03_Scrot"
apt-get update
apt-get --yes --no-install-recommends --print-uris install "${runtime[@]}" > "$out/package-uris.txt"
apt-get --yes --no-install-recommends --download-only install "${runtime[@]}"
cp /var/cache/apt/archives/*.deb "$out/02_SystemPackages/"
apt-get --yes --no-install-recommends install build-essential autoconf autoconf-archive automake pkg-config
apt-get --yes --no-install-recommends install libimlib2-dev libx11-dev libxcomposite-dev libxfixes-dev libxinerama-dev
mkdir /scrot-source
tar -xzf /out/scrot-source.tar.gz --strip-components=1 -C /scrot-source
cd /scrot-source
./autogen.sh
./configure --prefix=/usr/local
make -j2
make install DESTDIR=/scrot-install
cp COPYING /scrot-install/
cp /out/scrot-source.tar.gz /scrot-install/
tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -czf "$out/03_Scrot/scrot-linux-x64.tar.gz" -C /scrot-install .
