#!/bin/bash
# Disposable acceptance daemon: own storage, own network namespace, no host firewall changes.
set -euo pipefail
umask 077
trap 'code=$?; printf "offline-daemon: line %s failed, exit %s\n" "$LINENO" "$code" >&2' ERR
action=${1:?start or stop}
id=${2:?test id}
[[ $id =~ ^[0-9a-f]{32}$ ]] || exit 45
base=/srv/v8-ci/offline-acceptance/$id
runtime=/run/v8ci-offline-${id:0:12}
socket=$base/docker.sock

physical_directory() {
    local path=$1
    [[ $(realpath -m -- "$path") == "$path" ]] || exit 45
    if [[ ! -d $path ]]; then mkdir -m 700 -- "$path" || [[ -d $path ]]; fi
    [[ $(realpath -e -- "$path") == "$path" && -O $path ]] || exit 45
}
owned_daemon() {
    [[ -f $base/daemon.pid && ! -L $base/daemon.pid && -O $base/daemon.pid ]] || return 1
    IFS= read -r pid < "$base/daemon.pid" || [[ -n $pid ]]
    [[ $pid =~ ^[0-9]+$ && -r /proc/$pid/cmdline ]] || return 1
    tr '\0' '\n' < "/proc/$pid/cmdline" | grep -Fx -- "$base/data" >/dev/null
}
check_network() {
    [[ $(readlink /proc/self/ns/net) != "$(readlink /proc/$pid/ns/net)" ]]
    [[ -z $(nsenter --target "$pid" --net ip -o route show) ]]
    [[ -z $(nsenter --target "$pid" --net ip -o -6 route show default) ]]
    # Only loopback is permitted; there is no veth, bridge, LAN or internet route.
    nsenter --target "$pid" --net ip -o link show | awk -F': ' '$2 !~ /^lo(@|$)/ {bad=1} END {exit bad}'
    printf '%s\n' NO_EXTERNAL_ROUTES
}

case "$action" in
start)
    [[ $(id -u) == 0 ]]
    command -v dockerd >/dev/null
    command -v containerd >/dev/null
    command -v unshare >/dev/null
    command -v nsenter >/dev/null
    physical_directory /srv/v8-ci
    physical_directory /srv/v8-ci/offline-acceptance
    [[ ! -e $base && ! -e $runtime ]] || exit 45
    physical_directory "$base"
    physical_directory "$runtime"
    printf '{}\n' > "$base/daemon.json"
    nohup unshare --net /bin/bash -c '
        ip link set lo up
        base=$1; runtime=$2; shift 2
        containerd --address "$runtime/containerd.sock" --root "$base/containerd" --state "$runtime/containerd" > "$base/containerd.log" 2>&1 &
        printf "%s\n" "$!" > "$base/containerd.pid"
        for attempt in {1..60}; do [[ -S $runtime/containerd.sock ]] && break; sleep 0.25; done
        [[ -S $runtime/containerd.sock ]] || exit 45
        exec "$@"
        ' -- "$base" "$runtime" \
        dockerd --config-file "$base/daemon.json" --host "unix://$socket" \
        --containerd "$runtime/containerd.sock" \
        --data-root "$base/data" --exec-root "$runtime" --pidfile "$base/daemon.pid" \
        --bridge none --iptables=false --ip-forward=false --ip-masq=false \
        > "$base/daemon.log" 2>&1 </dev/null &
    printf '%s\n' "$!" > "$base/launcher.pid"
    ready=0
    for attempt in {1..60}; do
        if timeout 1s docker --host "unix://$socket" info --format '{{.ID}}' > "$base/engine.id" 2>/dev/null; then ready=1; break; fi
        sleep 0.25
    done
    if [[ $ready != 1 ]]; then tail -n 60 -- "$base/daemon.log" >&2; exit 45; fi
    owned_daemon
    check_network | tee "$base/network-proof.txt"
    printf 'OFFLINE_DAEMON_READY\t%s\t%s\t%s\n' "$base" "$pid" "$(cat "$base/engine.id")"
    ;;
stop)
    [[ ! -e $base ]] && exit 0
    [[ $(realpath -e -- "$base") == "$base" && -O $base ]] || exit 45
    if owned_daemon; then
        kill -TERM "$pid"
        for attempt in {1..60}; do
            [[ ! -r /proc/$pid/cmdline ]] && break
            # An exited orphan may remain a zombie until reaped; its cmdline is empty.
            [[ -z $(tr '\0' '\n' < "/proc/$pid/cmdline") ]] && break
            sleep 0.25
        done
        [[ ! -r /proc/$pid/cmdline || -z $(tr '\0' '\n' < "/proc/$pid/cmdline") ]] || exit 45
    elif [[ -f $base/daemon.pid ]]; then
        IFS= read -r pid < "$base/daemon.pid"
        [[ $pid =~ ^[0-9]+$ && ! -r /proc/$pid/cmdline ]] || exit 45
    fi
    # Startup can time out before dockerd writes daemon.pid. Stop that launcher first,
    # so it cannot create a daemon while its owned directories are being removed.
    if [[ -f $base/launcher.pid ]]; then
        IFS= read -r launcher < "$base/launcher.pid"
        [[ $launcher =~ ^[0-9]+$ ]] || exit 45
        if [[ -r /proc/$launcher/cmdline && -n $(tr '\0' '\n' < "/proc/$launcher/cmdline") ]]; then
            tr '\0' '\n' < "/proc/$launcher/cmdline" | grep -Fx -e "$base" -e "$base/data" >/dev/null
            kill -TERM "$launcher"
            for attempt in {1..60}; do
                [[ ! -r /proc/$launcher/cmdline || -z $(tr '\0' '\n' < "/proc/$launcher/cmdline") ]] && break
                sleep 0.25
            done
            [[ ! -r /proc/$launcher/cmdline || -z $(tr '\0' '\n' < "/proc/$launcher/cmdline") ]] || exit 45
        fi
    fi
    if [[ -f $base/containerd.pid ]]; then
        IFS= read -r child < "$base/containerd.pid"
        [[ $child =~ ^[0-9]+$ ]] || exit 45
        if [[ -r /proc/$child/cmdline && -n $(tr '\0' '\n' < "/proc/$child/cmdline") ]]; then
            tr '\0' '\n' < "/proc/$child/cmdline" | grep -Fx -- "$base/containerd" >/dev/null
            kill -TERM "$child"
            for attempt in {1..60}; do
                [[ ! -r /proc/$child/cmdline || -z $(tr '\0' '\n' < "/proc/$child/cmdline") ]] && break
                sleep 0.25
            done
            [[ ! -r /proc/$child/cmdline || -z $(tr '\0' '\n' < "/proc/$child/cmdline") ]] || exit 45
        fi
    fi
    # Both absolute targets are fixed under the unique, checked test identity.
    [[ $(realpath -m -- "$runtime") == "$runtime" ]] || exit 45
    if [[ -e $runtime ]]; then [[ -O $runtime && ! -L $runtime ]]; rm -rf -- "$runtime"; fi
    rm -rf -- "$base"
    ;;
*) exit 45;;
esac
