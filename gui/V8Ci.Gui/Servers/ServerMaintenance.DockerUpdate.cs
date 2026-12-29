namespace V8Ci.Gui.Servers;

public sealed partial class ServerMaintenance
{
    public async Task<ServerInspection> UpdateDockerAsync(bool confirmed, CancellationToken ct, string directStateRoot = "/srv/v8-ci")
    {
        if (!confirmed) throw new InvalidOperationException("Подтвердите обновление Docker Engine: служба может перезапуститься.");
        var initial = await InspectAsync(ct);
        if (initial.DockerStatus != ServerDockerStatus.Running)
            throw new InvalidOperationException(initial.Message ?? "Для обновления нужен работающий Docker Engine.");
        var os = await ReadOsAsync(ct);
        if (!IsSupported(os.Id, os.Codename))
            throw new InvalidOperationException("Автоматическое обновление Docker доступно для поддерживаемых выпусков Debian и Ubuntu.");

        const string command = """
            if [ "$(id -u)" = 0 ]; then exec sh -s
            elif command -v sudo >/dev/null 2>&1 && sudo -n true; then exec sudo -n sh -s
            else printf '%s\n' 'Для обновления Docker нужны root или доступный sudo без запроса пароля.' >&2; exit 77
            fi
            """;
        var script = DockerUpdate.Replace("{{DIRECT_RUN_ROOT}}", ServerSsh.Quote(ServerSsh.ValidateAbsolutePath(directStateRoot).TrimEnd('/') + "/direct"), StringComparison.Ordinal);
        var updated = await ssh.RunAsync(ShellText(command), ct, ShellText(script), TimeSpan.FromMinutes(15));
        if (updated.ExitCode != 0)
            throw new InvalidOperationException($"Обновление Docker завершилось с ошибкой ({updated.ExitCode}). {updated.Error.Trim()}");
        var after = await InspectAsync(ct);
        if (after.DockerStatus != ServerDockerStatus.Running)
            throw new InvalidOperationException("Пакеты Docker обработаны, но работу Engine после обновления подтвердить не удалось. " + after.Message);
        return after with { Message = after.DockerVersion == initial.DockerVersion
            ? $"Пакеты Docker проверены и обновлены при наличии новых версий. Docker Engine {after.DockerVersion}."
            : $"Docker Engine обновлён: {initial.DockerVersion} → {after.DockerVersion}." };
    }

    private const string DockerUpdate = """
        set -eu
        export LC_ALL=C DEBIAN_FRONTEND=noninteractive
        . /etc/os-release
        case "${ID:-}:${VERSION_CODENAME:-}" in
            debian:bookworm|debian:trixie|ubuntu:jammy|ubuntu:noble|ubuntu:resolute|ubuntu:stonking) ;;
            *) printf '%s\n' 'Дистрибутив не поддерживается.' >&2; exit 65 ;;
        esac
        if [ -e /run/v8-ci-maintenance.lock ] || [ -L /run/v8-ci-maintenance.lock ]; then
            [ ! -L /run/v8-ci-maintenance.lock ] && [ -f /run/v8-ci-maintenance.lock ] || exit 75
            [ "$(stat -c '%u:%a:%h' /run/v8-ci-maintenance.lock)" = 0:644:1 ] || exit 75
            exec 8</run/v8-ci-maintenance.lock
            flock -xn 8 || exit 75
        fi
        exec 9>/run/v8-ci-docker-update.lock
        chmod 0644 /run/v8-ci-docker-update.lock
        # Managed image builders hold a shared read lock on this persistent file.
        flock -n 9 || { printf '%s\n' 'Другое обновление Docker уже выполняется.' >&2; exit 75; }
        if [ "$(dpkg-query -W -f='${db:Status-Status}' docker-ce 2>/dev/null || true)" != installed ] ||
           ! dpkg-query -S "$(readlink -f "$(command -v docker)")" | grep -q '^docker-ce-cli: '; then
            printf '%s\n' 'Автоматически обновляется только Docker CE из официального apt-репозитория. Для docker.io, Snap и других установок требуется ручное обновление.' >&2
            exit 65
        fi
        check_idle() {
            containers=$(docker ps -q) || return 1
            if [ -n "$containers" ]; then
                printf '%s\n' 'Обновление запрещено: на сервере работают контейнеры. Дождитесь завершения работ и остановите их самостоятельно.' >&2
                return 75
            fi
            for builds in /srv/v8-ci/ci-image-builds {{DIRECT_RUN_ROOT}}; do
              if [ -d "$builds" ]; then
                locks=$(find "$builds" -type f \( -name worker.lock -o -name finalize.lock \)) || return 1
                printf '%s\n' "$locks" | while IFS= read -r lock; do
                    [ -n "$lock" ] || continue
                    flock -n "$lock" -c true || {
                        printf '%s\n' 'Обновление запрещено: выполняется сборка CI-образа v8-ci.' >&2
                        exit 75
                    }
                done || return 75
              fi
            done
        }
        check_idle
        apt-get -o DPkg::Lock::Timeout=0 -o APT::Update::Error-Mode=any update
        packages=''
        engine_version=''
        for pkg in docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin; do
            installed=$(dpkg-query -W -f='${db:Status-Status} ${Version}' "$pkg" 2>/dev/null || true)
            case "$installed" in 'installed '*) installed=${installed#installed } ;; *) continue ;; esac
            candidate=$(apt-cache policy "$pkg" | awk '/Candidate:/ {print $2}')
            if [ -z "$candidate" ] || [ "$candidate" = '(none)' ] ||
               ! apt-cache madison "$pkg" | awk -F '|' -v version="$candidate" -v repo="https://download.docker.com/linux/$ID" '
                   {v=$2; gsub(/^[ \t]+|[ \t]+$/, "", v); source=$3; sub(/^[ \t]+/, "", source);
                    if (v == version && index(source, repo " ") == 1) found=1} END {exit !found}'; then
                printf 'Не найдена официальная apt-версия пакета %s. Проверьте репозиторий download.docker.com.\n' "$pkg" >&2
                exit 65
            fi
            if dpkg --compare-versions "$candidate" lt "$installed"; then
                printf 'Понижение версии %s запрещено.\n' "$pkg" >&2; exit 65
            fi
            packages="$packages $pkg=$candidate"
            if [ "$pkg" = docker-ce ]; then engine_version=${candidate#*:}; engine_version=${engine_version%%-*}; fi
        done
        check_idle
        # apt itself arbitrates package-manager locks; never terminate another apt/dpkg process.
        apt-get -o DPkg::Lock::Timeout=0 install -y --no-remove --only-upgrade $packages
        attempt=0
        while [ "$attempt" -lt 15 ]; do
            version=$(docker version --format '{{.Server.Version}}' 2>/dev/null) || version=''
            if [ "$version" = "$engine_version" ]; then printf '%s\n' "$version"; exit 0; fi
            attempt=$((attempt + 1))
            sleep 2
        done
        printf '%s\n' 'Не удалось подтвердить запуск Docker Engine с выбранной apt-версией. Проверьте службу Docker вручную.' >&2
        exit 70
        """;
}
