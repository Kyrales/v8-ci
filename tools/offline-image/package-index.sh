#!/bin/bash
set -euo pipefail
for package in /packages/*.deb; do
    dpkg-deb --field "$package"
    printf 'Filename: ./%s\n' "${package##*/}"
    printf 'Size: %s\n' "$(stat -c %s "$package")"
    printf 'MD5sum: %s\n' "$(md5sum "$package" | cut -d' ' -f1)"
    printf 'SHA256: %s\n\n' "$(sha256sum "$package" | cut -d' ' -f1)"
done | gzip -n > /packages/Packages.gz
