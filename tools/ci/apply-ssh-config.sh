#!/bin/bash
# Apply only a changed snippet. Socket activation requires a separate explicit
# operator procedure; HUP can lose its inherited listening socket on Debian.
set -euo pipefail
candidate=$1
target=$2
if test -e "$target" && cmp -s "$candidate" "$target"; then exit 0; fi
if systemctl is-active --quiet ssh.socket; then
    echo 'SSH snippet not changed: active ssh.socket requires an explicit operator apply procedure' >&2
    exit 2
fi
backup=$(mktemp)
existed=false
if test -e "$target"; then cp -p -- "$target" "$backup"; existed=true; fi
restore() {
    if "$existed"; then cp -p -- "$backup" "$target"; else rm -f -- "$target"; fi
}
trap 'rm -f -- "$backup"' EXIT
install -m 0644 -- "$candidate" "$target"
if ! sshd -t; then restore; exit 1; fi
if systemctl is-active --quiet ssh.service; then
    if ! systemctl reload ssh.service; then
        restore
        echo 'SSH reload failed; original snippet restored; inspect service manually' >&2
        exit 1
    fi
fi
