using System.IO;
using System.Text.RegularExpressions;
using Renci.SshNet.Common;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

internal enum RebootNeed { Required, NotRequired, Unknown }
internal sealed record MaintenanceProgress(string Stage, int? Percent = null);

public sealed partial class ServerMaintenance
{
    internal async Task<RebootNeed> UpdatePackagesAsync(IProgress<MaintenanceProgress>? progress,
        CancellationToken ct, string stateRoot = "/srv/v8-ci")
    {
        if (ValidateAbsolutePath(stateRoot) == "/")
            throw new ArgumentException("Для обслуживания нужен каталог состояния v8-ci.", nameof(stateRoot));
        progress?.Report(new("Проверяем сервер и устанавливаем системные обновления…"));
        const string command = """
            if [ "$(id -u)" = 0 ]; then exec sh -s
            elif command -v sudo >/dev/null 2>&1 && sudo -n true; then exec sudo -n sh -s
            else exit 77
            fi
            """;
        var script = "state_root=" + Quote(stateRoot) + "\n" + SystemMaintenanceGuard + "\n" + PackageUpdate;
        var result = await ssh.RunAsync(ShellText(command), ct, ShellText(script), TimeSpan.FromMinutes(45));
        if (result.ExitCode != 0)
            throw new InvalidOperationException(result.ExitCode switch
            {
                65 => "Автоматическое обновление пакетов для этого дистрибутива недоступно.",
                69 => "Не удалось обновить индексы APT. Проверьте доступность и настройки репозиториев.",
                73 => "Обновление требует удаления пакетов. Пакеты оставлены без изменений.",
                75 => "Сервер занят или блокировка обслуживания недоступна.",
                77 => "Для обновления пакетов нужны root или sudo без запроса пароля.",
                100 => "APT не завершил обновление. Проверьте состояние пакетов и блокировок.",
                _ => $"Обновление пакетов завершилось с ошибкой ({result.ExitCode})."
            });

        var markers = result.Output.ReplaceLineEndings("\n").Split('\n')
            .Where(line => line.StartsWith("v8ci-reboot-status=", StringComparison.Ordinal)).ToArray();
        return markers switch
        {
            ["v8ci-reboot-status=required"] => RebootNeed.Required,
            ["v8ci-reboot-status=not-required"] => RebootNeed.NotRequired,
            ["v8ci-reboot-status=unknown"] => RebootNeed.Unknown,
            _ => throw new InvalidOperationException("Сервер не подтвердил завершение обновления пакетов.")
        };
    }

    internal async Task RebootAsync(IProgress<MaintenanceProgress>? progress, CancellationToken ct,
        string stateRoot = "/srv/v8-ci", TimeSpan? pollInterval = null, TimeSpan? waitLimit = null)
    {
        if (ValidateAbsolutePath(stateRoot) == "/")
            throw new ArgumentException("Для обслуживания нужен каталог состояния v8-ci.", nameof(stateRoot));
        var previous = await ReadBootSessionAsync(ct);
        const string command = """
            if [ "$(id -u)" = 0 ]; then exec sh -s
            elif command -v sudo >/dev/null 2>&1 && sudo -n true; then exec sudo -n sh -s
            else exit 77
            fi
            """;
        progress?.Report(new("Отправляем запрос перезагрузки…"));
        try
        {
            var result = await ssh.RunAsync(ShellText(command), ct, ShellText("state_root=" + Quote(stateRoot)
                + "\n" + SystemMaintenanceGuard + "\n" + RebootCommand), TimeSpan.FromSeconds(45));
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"Запрос перезагрузки отклонён сервером ({result.ExitCode}).");
        }
        catch (Exception error) when (IsReconnectError(error))
        {
            // The connection can close after systemd accepted the request. Never dispatch it twice.
        }
        progress?.Report(new("Ожидаем восстановления SSH и Docker…"));
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waiting.CancelAfter(waitLimit ?? TimeSpan.FromMinutes(5));
        try
        {
            while (true)
            {
                waiting.Token.ThrowIfCancellationRequested();
                try
                {
                    if (await ReadBootSessionAsync(waiting.Token) != previous)
                    {
                        var docker = await ssh.RunAsync("docker version --format '{{.Server.Version}}'",
                            waiting.Token, timeout: TimeSpan.FromSeconds(10));
                        if (docker.ExitCode == 0 && !string.IsNullOrWhiteSpace(docker.Output))
                            return;
                    }
                }
                catch (Exception error) when (IsReconnectError(error)) { }
                await Task.Delay(pollInterval ?? TimeSpan.FromSeconds(4), waiting.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Не удалось подтвердить новую загрузку сервера и восстановление Docker.");
        }
    }

    private static bool IsReconnectError(Exception error) => error is not ServerHostKeyException
        && error is not SshAuthenticationException
        && error.InnerException is not SshAuthenticationException
        && (error is IOException or TimeoutException or SshConnectionException);

    private async Task<string> ReadBootSessionAsync(CancellationToken ct)
    {
        const string probe = """
            set -eu
            boot=$(awk '$1 == "btime" {print $2}' /proc/stat)
            init=$(sed 's/^.*) //' /proc/1/stat | awk '{print $20}')
            printf '%s.%s\n' "$boot" "$init"
            """;
        var result = await ssh.RunAsync(ShellText(probe), ct, timeout: TimeSpan.FromSeconds(10));
        var session = result.Output.Trim();
        if (result.ExitCode != 0 || !Regex.IsMatch(session, @"\A[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant))
            throw new IOException("Сервер не подтвердил идентификатор сеанса загрузки.");
        return session;
    }

    private const string SystemMaintenanceGuard = """
        set -eu
        export LC_ALL=C
        lock=/run/v8-ci-maintenance.lock
        [ ! -L "$lock" ] && [ -f "$lock" ] && [ "$(stat -c '%u:%a:%h' "$lock")" = 0:644:1 ] || exit 75
        exec 9<"$lock"
        flock -xn 9 || exit 75
        check_idle() {
            if command -v docker >/dev/null 2>&1; then
                containers=$(docker ps -q) || return 75
                [ -z "$containers" ] || return 75
            fi
            for root in /srv/v8-ci/ci-image-builds "$state_root/direct"; do
                [ ! -L "$root" ] || return 75
                [ -d "$root" ] || continue
                find "$root" -type f \( -name worker.lock -o -name finalize.lock \) \
                    -exec sh -c 'for lock do flock -n "$lock" -c true || exit 75; done' sh {} + || return 75
            done
        }
        check_idle
        """;

    private const string PackageUpdate = """
        export DEBIAN_FRONTEND=noninteractive NEEDRESTART_MODE=l
        . /etc/os-release
        case "$ID:$VERSION_CODENAME" in
            debian:bookworm|debian:trixie|ubuntu:jammy|ubuntu:noble|ubuntu:resolute|ubuntu:stonking) ;;
            *) exit 65 ;;
        esac
        apt-get -o Acquire::Retries=1 -o Acquire::http::Timeout=15 -o Acquire::https::Timeout=15 \
                -o DPkg::Lock::Timeout=0 -o APT::Update::Error-Mode=any update >&2 || exit 69
        check_idle
        simulation=$(apt-get -s dist-upgrade) || exit 100
        if printf '%s\n' "$simulation" | grep -q '^Remv '; then exit 73; fi
        apt-get -y --no-remove -o DPkg::Lock::Timeout=0 -o Dpkg::Options::=--force-confdef \
                -o Dpkg::Options::=--force-confold upgrade >&2 || exit 100
        if [ -f /run/reboot-required ] && [ ! -L /run/reboot-required ]; then
            printf '%s\n' 'v8ci-reboot-status=required'
        elif [ -e /run/reboot-required ] || [ -L /run/reboot-required ]; then
            printf '%s\n' 'v8ci-reboot-status=unknown'
        elif [ "$ID" = ubuntu ] && dpkg-query -W -f='${db:Status-Status}' update-notifier-common 2>/dev/null | grep -qx installed; then
            printf '%s\n' 'v8ci-reboot-status=not-required'
        else
            printf '%s\n' 'v8ci-reboot-status=unknown'
        fi
        """;

    private const string RebootCommand = """
        systemctl --no-block reboot
        # Keep the maintenance descriptor open while systemd starts shutdown.
        sleep 40
        """;
}
