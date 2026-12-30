using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public enum ServerDockerStatus { Unknown, Missing, Running, DaemonUnavailable, PermissionDenied }

public sealed record ServerInspection(ServerDockerStatus DockerStatus, string? DockerVersion, string? V8CiVersion,
    string? OperatingSystem, bool CanInstallDocker, string? Message);

public sealed record ServerInstallResult(bool Succeeded, ServerInspection Inspection, string? Error);

public sealed partial class ServerMaintenance
{
    public const string DockerPackages = "docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin";
    private const string OsProbe = """
        . /etc/os-release && printf '%s\n' "$ID" "${VERSION_CODENAME:-}" "$PRETTY_NAME"
        """;
    private static readonly Regex BinaryVersion = new(@"\Av8-ci \d+\.\d+\.\d+(?:[-+][\w.+-]+)?\z");
    private static readonly ServerInspection Unavailable = new(ServerDockerStatus.Unknown, null, null, null, false,
        "Состояние сервера не удалось проверить.");
    private readonly IServerSsh ssh;
    private readonly string binaryPath;
    private readonly string? releaseManifestPath;
    private readonly string binaryDirectory;

    public ServerMaintenance(IServerSsh ssh, string binaryPath, string? releaseManifestPath = null)
    {
        if (ValidateAbsolutePath(binaryPath) == "/" || (releaseManifestPath is not null &&
            (ValidateAbsolutePath(releaseManifestPath) == "/" || Parent(releaseManifestPath) != Parent(binaryPath) || releaseManifestPath == binaryPath)))
            throw new ArgumentException("Укажите абсолютный путь к бинарнику и соседнему манифесту на Linux.", nameof(binaryPath));
        this.ssh = ssh;
        this.binaryPath = binaryPath;
        this.releaseManifestPath = releaseManifestPath;
        binaryDirectory = Parent(binaryPath);
    }

    public async Task<ServerInspection> InspectAsync(CancellationToken ct)
    {
        var docker = await ssh.RunAsync("if ! command -v docker >/dev/null 2>&1; then exit 127; fi; LC_ALL=C docker version --format '{{.Server.Version}}'", ct);
        var status = docker.ExitCode switch
        {
            127 => ServerDockerStatus.Missing,
            0 when !string.IsNullOrWhiteSpace(docker.Output) => ServerDockerStatus.Running,
            _ when Has(docker.Error, "permission denied") || Has(docker.Error, "access denied") => ServerDockerStatus.PermissionDenied,
            _ when Has(docker.Error, "Cannot connect") || Has(docker.Error, "connection refused") ||
                   Has(docker.Error, "Is the docker daemon running") || Has(docker.Error, "no such file or directory") =>
                ServerDockerStatus.DaemonUnavailable,
            _ => ServerDockerStatus.Unknown,
        };
        var version = await ssh.RunAsync($"test -x {Quote(binaryPath)} && {Quote(binaryPath)} --version", ct);
        var os = await ReadOsAsync(ct);
        var message = status switch
        {
            ServerDockerStatus.Missing when !IsSupported(os.Id, os.Codename) =>
                "Docker не установлен. Автоматическая установка доступна для поддерживаемых выпусков Debian и Ubuntu.",
            ServerDockerStatus.DaemonUnavailable => "Docker установлен, но демон недоступен.",
            ServerDockerStatus.PermissionDenied => "У пользователя SSH нет доступа к Docker Engine.",
            ServerDockerStatus.Unknown => "Состояние Docker Engine не удалось определить.",
            _ => null,
        };
        return new(status, status == ServerDockerStatus.Running ? docker.Output.Trim() : null,
            version.ExitCode == 0 && BinaryVersion.IsMatch(version.Output.Trim()) ? version.Output.Trim() : null,
            os.Name, status == ServerDockerStatus.Missing && IsSupported(os.Id, os.Codename), message);
    }

    public async Task<ServerInspection> InstallDockerAsync(bool confirmed, CancellationToken ct)
    {
        if (!confirmed) throw new InvalidOperationException("Подтвердите установку Docker Engine и его плагинов.");
        var initial = await InspectAsync(ct);
        if (initial.DockerStatus == ServerDockerStatus.Running) return initial;
        if (!initial.CanInstallDocker) throw new InvalidOperationException(initial.Message ?? "Установка Docker недоступна.");

        var command = """
            if [ "$(id -u)" = 0 ]; then exec sh -s
            elif command -v sudo >/dev/null 2>&1 && sudo -n true; then exec sudo -n sh -s
            else printf '%s\n' 'Для установки Docker нужны root или доступный sudo без запроса пароля.' >&2; exit 77
            fi
            """;
        var installed = await ssh.RunAsync(ShellText(command), ct, ShellText(DockerInstallation), TimeSpan.FromMinutes(15));
        if (installed.ExitCode != 0) throw new InvalidOperationException(
            $"Установка Docker завершилась с ошибкой ({installed.ExitCode}). {installed.Error.Trim()}");
        return await InspectAsync(ct);
    }

    public async Task<ServerInstallResult> InstallV8CiAsync(string localBinaryPath, CancellationToken ct,
        Func<Func<CancellationToken, Task>, CancellationToken, Task>? coordinate = null,
        Action<string,string?>? deploymentCheckpoint = null)
    {
        ServerInspection? before = null;
        string? staging = null;
        var deploymentDispatched = false;
        var deploymentAnswered = false;
        string? deployedVersion = null;
        try
        {
            if (!Path.IsPathFullyQualified(localBinaryPath) || Path.GetFileName(localBinaryPath) != "v8-ci")
                throw new ArgumentException("Выберите файл v8-ci по полному локальному пути.", nameof(localBinaryPath));
            await using var binary = new FileStream(localBinaryPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, useAsync: true);
            var expectedSha = await ReadChecksumAsync(localBinaryPath, ct);
            var architecture = await ReadArchitectureAsync(binary, ct);
            binary.Position = 0;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(binary, ct)).ToLowerInvariant();
            if (hash != expectedSha) throw new InvalidDataException("SHA-256 бинарника отличается от значения в v8-ci.sha256.");
            binary.Position = 0;

            var host = await ssh.RunAsync("printf '%s %s\n' \"$(uname -s)\" \"$(uname -m)\"", ct);
            if (host.ExitCode != 0 || host.Output.Trim() != "Linux " + architecture)
                throw new InvalidOperationException($"Требуется Linux {architecture}. Сервер сообщил: {host.Output.Trim()}.");
            before = await InspectAsync(ct);
            var parent = Quote(binaryDirectory);
            var prepare = await ssh.RunAsync($"umask 077; if [ -w {parent} ]; then mktemp -d -- {Quote(Child(binaryDirectory, ".v8-ci-install.XXXXXXXXXX"))}; " +
                "else mktemp -d -- /tmp/.v8-ci-install.XXXXXXXXXX; fi", ct);
            var stagingPath = prepare.Output.Trim();
            if (prepare.ExitCode != 0 || !IsStagingDirectory(stagingPath))
                throw new InvalidOperationException("Не удалось создать закрытый временный каталог на сервере.");
            staging = stagingPath;
            var upload = Child(stagingPath, "v8-ci");
            await ssh.UploadAsync(binary, upload, ct);

            async Task DeployAsync(CancellationToken token)
            {
                if (deploymentCheckpoint is not null)
                {
                    var target = Quote(binaryPath);
                    var before = await ssh.RunAsync($"if [ -f {target} ]; then sha256sum -- {target} | cut -d ' ' -f 1; fi",token);
                    if (before.ExitCode != 0) throw new IOException("Не удалось проверить предыдущий бинарник.");
                    var hashBefore = before.Output.Trim();
                    if (hashBefore.Length != 0 && !Regex.IsMatch(hashBefore,@"\A[a-f0-9]{64}\z"))
                        throw new IOException("Не удалось проверить контрольную сумму предыдущего бинарника.");
                    deploymentCheckpoint(expectedSha,hashBefore.Length == 0 ? null : hashBefore);
                }
                var command = $$"""
                    if [ -w {{parent}} ]; then exec sh -s
                    elif command -v sudo >/dev/null 2>&1 && sudo -n true; then exec sudo -n sh -s
                    else printf '%s\n' 'Нет прав записи в каталог v8-ci. Нужен доступный sudo.' >&2; exit 77
                    fi
                    """;
                var script = $"bin={Quote(binaryPath)}\nmanifest={Quote(releaseManifestPath ?? "")}\n" +
                    $"upload={Quote(upload)}\nexpected={Quote(expectedSha)}\n" + ShellText(BinaryInstallation);
                deploymentDispatched = true;
                var result = await ssh.RunAsync(ShellText(command), token, script, TimeSpan.FromMinutes(2));
                deploymentAnswered = true;
                if (result.ExitCode != 0 || !BinaryVersion.IsMatch(result.Output.Trim()))
                    throw new InvalidOperationException($"Установка v8-ci завершилась с ошибкой ({result.ExitCode}). {result.Error.Trim()}");
                deployedVersion = result.Output.Trim();
            }

            if (coordinate is null) await DeployAsync(ct);
            else await coordinate(DeployAsync, ct);
            if (deployedVersion is null) throw new InvalidOperationException("Установку v8-ci не удалось подтвердить.");
            var after = await InspectAsync(ct);
            if (after.V8CiVersion != deployedVersion) throw new InvalidOperationException("Не удалось повторно проверить установленную версию v8-ci.");
            return new(true, after, null);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var inspection = before is null ? Unavailable : await InspectAfterFailureAsync(ct);
            var message = deploymentDispatched && !deploymentAnswered ? "Исход установки неизвестен. " + error.Message : error.Message;
            return new(false, inspection, message);
        }
        finally
        {
            // Keep the upload while the remote transaction may still be running after a lost SSH response.
            if (staging is not null && (!deploymentDispatched || deploymentAnswered))
            {
                try
                {
                    await ssh.RunAsync($"rm -f -- {Quote(Child(staging, "v8-ci"))}; rmdir -- {Quote(staging)}", CancellationToken.None);
                }
                catch (Exception) { /* A closed session can leave the isolated upload for inspection. */ }
            }
        }
    }

    private async Task<ServerInspection> InspectAfterFailureAsync(CancellationToken ct)
    {
        try { return await InspectAsync(ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return Unavailable; }
    }

    private async Task<(string Id, string Codename, string? Name)> ReadOsAsync(CancellationToken ct)
    {
        var probe = await ssh.RunAsync(OsProbe, ct);
        var os = probe.Output.TrimEnd().Split('\n');
        return probe.ExitCode == 0 && os.Length == 3
            ? (os[0].Trim(), os[1].Trim(), os[2].Trim())
            : ("", "", null);
    }

    private bool IsStagingDirectory(string path)
    {
        if (!path.StartsWith('/') || (Parent(path) != binaryDirectory && Parent(path) != "/tmp")) return false;
        return Regex.IsMatch(path[(path.LastIndexOf('/') + 1)..], @"\A\.v8-ci-install\.[a-zA-Z0-9]+\z");
    }

    private static async Task<string> ReadChecksumAsync(string binaryPath, CancellationToken ct)
    {
        var path = binaryPath + ".sha256";
        if (!File.Exists(path) || new FileInfo(path).Length > 1024)
            throw new InvalidDataException("Рядом с бинарником требуется файл v8-ci.sha256.");
        var checksum = await File.ReadAllTextAsync(path, ct);
        var match = Regex.Match(checksum.Trim(), @"\A(?<hash>[0-9a-fA-F]{64})[ \t]+\*?(?<name>[^\r\n]+)\z");
        if (!match.Success || match.Groups["name"].Value != Path.GetFileName(binaryPath))
            throw new InvalidDataException("v8-ci.sha256 должен содержать SHA-256 и имя выбранного файла.");
        return match.Groups["hash"].Value.ToLowerInvariant();
    }

    private static async Task<string> ReadArchitectureAsync(Stream binary, CancellationToken ct)
    {
        var elf = new byte[64];
        if (await binary.ReadAtLeastAsync(elf, elf.Length, false, ct) != elf.Length ||
            !elf.AsSpan(0, 7).SequenceEqual(new byte[] { 0x7f, 0x45, 0x4c, 0x46, 2, 1, 1 }) ||
            elf[7] is not (0 or 3) || BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(16, 2)) is not (2 or 3))
            throw new InvalidDataException("Выберите 64-битный Linux ELF-бинарник v8-ci.");
        return BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(18, 2)) switch
        {
            62 => "x86_64",
            183 => "aarch64",
            _ => throw new InvalidDataException("Архитектура Linux ELF-бинарника не поддерживается."),
        };
    }

    private static bool IsSupported(string id, string codename) =>
        (id, codename) is ("debian", "bookworm" or "trixie") or ("ubuntu", "jammy" or "noble" or "resolute" or "stonking");

    private static bool Has(string text, string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
    private static string Parent(string path) => path[..path.LastIndexOf('/')].PadRight(1, '/');
    private static string Child(string directory, string name) => directory.TrimEnd('/') + "/" + name;
    private static string ShellText(string script) => script.Replace("\r\n", "\n");

    private const string DockerInstallation = """
        set -eu
        . /etc/os-release
        case "${ID:-}:${VERSION_CODENAME:-}" in
            debian:bookworm|debian:trixie|ubuntu:jammy|ubuntu:noble|ubuntu:resolute|ubuntu:stonking) ;;
            *) printf '%s\n' 'Дистрибутив не поддерживается.' >&2; exit 65 ;;
        esac
        if command -v docker >/dev/null 2>&1; then exit 0; fi
        conflicts=''
        for pkg in docker.io docker-compose docker-compose-v2 docker-doc docker-buildx podman-docker containerd runc; do
            if [ "$(dpkg-query -W -f='${db:Status-Status}' "$pkg" 2>/dev/null)" = installed ]; then
                conflicts="$conflicts $pkg"
            fi
        done
        if [ -n "$conflicts" ]; then
            printf 'Конфликтующие пакеты:%s\n' "$conflicts" >&2
            exit 66
        fi
        export DEBIAN_FRONTEND=noninteractive
        repo="https://download.docker.com/linux/$ID"
        apt-get update
        apt-get install -y --no-remove ca-certificates curl python3
        install -m 0755 -d /etc/apt/keyrings
        key=$(mktemp /etc/apt/keyrings/docker.asc.XXXXXXXXXX)
        sources=$(mktemp /etc/apt/sources.list.d/docker.sources.XXXXXXXXXX)
        trap 'rm -f -- "$key" "$sources"' EXIT
        curl --fail --silent --show-error --location --proto '=https' --proto-redir '=https' "$repo/gpg" -o "$key"
        chmod 0644 "$key"
        mv -Tf -- "$key" /etc/apt/keyrings/docker.asc
        printf 'Types: deb\nURIs: %s\nSuites: %s\nComponents: stable\nArchitectures: %s\nSigned-By: /etc/apt/keyrings/docker.asc\n' \
            "$repo" "$VERSION_CODENAME" "$(dpkg --print-architecture)" > "$sources"
        chmod 0644 "$sources"
        mv -Tf -- "$sources" /etc/apt/sources.list.d/docker.sources
        apt-get update
        apt-get install -y --no-remove docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
        docker version --format '{{.Server.Version}}'
        """;

    private const string BinaryInstallation = """
        set -eu
        umask 077
        exec 6</srv
        flock -sn 6 || exit 75
        parent=$(dirname -- "$bin")
        maintenance=/run/v8-ci-maintenance.lock
        if command -v systemd-tmpfiles >/dev/null 2>&1 &&
           [ -d /etc/tmpfiles.d ] && [ -d /run/systemd/system ]; then
            definition=/etc/tmpfiles.d/v8-ci-maintenance.conf
            expected_definition='f /run/v8-ci-maintenance.lock 0644 root root -'
            [ ! -L "$definition" ] || exit 75
            if [ ! -e "$definition" ]; then
                (umask 022; set -C; printf '%s\n' "$expected_definition" > "$definition")
            fi
            [ -f "$definition" ] &&
                [ "$(stat -c '%u:%a:%h' "$definition")" = 0:644:1 ] &&
                [ "$(cat "$definition")" = "$expected_definition" ] || exit 75
            if [ ! -e "$maintenance" ] && [ ! -L "$maintenance" ]; then
                systemd-tmpfiles --create "$definition"
            fi
        fi
        if [ -e "$maintenance" ] || [ -L "$maintenance" ]; then
            [ ! -L "$maintenance" ] && [ -f "$maintenance" ] || exit 75
            [ "$(stat -c '%u:%a:%h' "$maintenance")" = 0:644:1 ] || exit 75
            exec 8<"$maintenance"
            flock -xn 8 || exit 75
        fi
        exec 9>"$parent/.v8-ci-install.lock"
        flock -n 9 || { printf '%s\n' 'Другая установка v8-ci выполняется.' >&2; exit 75; }
        state=$(mktemp -d -- "$parent/.v8-ci-transaction.XXXXXXXXXX")
        changed=0
        had_bin=0
        had_manifest=0
        finish() {
            rc=$?
            trap - EXIT HUP INT TERM
            set +e
            if [ "$rc" -ne 0 ] && [ "$changed" = 1 ]; then
                restored=1
                if [ "$had_bin" = 1 ]; then
                    mv -Tf -- "$state/previous" "$bin" &&
                        [ "$(sha256sum -- "$bin" | cut -d ' ' -f 1)" = "$old_sha" ] &&
                        { [ -z "$old_version" ] || [ "$("$bin" --version)" = "$old_version" ]; } || restored=0
                else
                    rm -f -- "$bin" || restored=0
                fi
                if [ -n "$manifest" ]; then
                    if [ "$had_manifest" = 1 ]; then
                        mv -Tf -- "$state/previous.properties" "$manifest" || restored=0
                    else
                        rm -f -- "$manifest" || restored=0
                    fi
                fi
                if [ "$restored" != 1 ]; then
                    printf 'Не удалось восстановить прежнюю установку. Каталог восстановления: %s\n' "$state" >&2
                    exit 99
                fi
            fi
            # Successful replacement and successful rollback both release their backups.
            # Failed rollback exits above and deliberately retains its recovery directory.
            rm -f -- "$state/new" "$state/new.properties" "$state/previous" "$state/previous.properties"
            if ! rmdir -- "$state"; then
                printf 'Не удалось очистить каталог установки: %s\n' "$state" >&2
                [ "$rc" -ne 0 ] || rc=97
            fi
            exit "$rc"
        }
        trap finish EXIT
        trap 'exit 98' HUP INT TERM
        if [ -L "$bin" ] || { [ -e "$bin" ] && [ ! -f "$bin" ]; }; then
            printf '%s\n' 'Путь v8-ci должен указывать на обычный файл.' >&2
            exit 65
        fi
        if [ -n "$manifest" ] && { [ -L "$manifest" ] || { [ -e "$manifest" ] && [ ! -f "$manifest" ]; }; }; then
            printf '%s\n' 'Манифест релиза должен быть обычным файлом.' >&2
            exit 65
        fi
        install -m 0755 -- "$upload" "$state/new"
        printf '%s  %s\n' "$expected" "$state/new" | sha256sum --check --status
        version=$("$state/new" --version)
        printf '%s\n' "$version" | grep -Eq '^v8-ci [0-9]+\.[0-9]+\.[0-9]+([-+][0-9A-Za-z.+-]+)?$'
        if [ "$bin" != /usr/local/bin/v8-ci ] && [ -f "$maintenance" ]; then
            registry=/etc/v8-ci/maintenance-installations
            [ "$(realpath -m -- "$registry")" = "$registry" ] || exit 75
            if [ ! -e "$registry" ]; then install -d -m 0755 -- "$registry"; fi
            [ "$(stat -c '%u:%a' -- "$registry")" = 0:755 ] || exit 75
            digest=$(printf %s "$bin" | sha256sum)
            receipt="$registry/${digest%% *}"
            [ ! -L "$receipt" ] || exit 75
            if [ ! -e "$receipt" ]; then
                (set -C; printf '%s\n' "$bin" > "$receipt")
            fi
            [ -f "$receipt" ] && [ "$(stat -c '%u:%a:%h' -- "$receipt")" = 0:600:1 ] &&
                [ "$(cat "$receipt")" = "$bin" ] || exit 75
        fi
        if [ -f "$bin" ]; then
            mode=$(stat -c '%a' -- "$bin")
            if [ "$((0$mode & 06022))" -ne 0 ]; then
                printf '%s\n' 'Existing v8-ci has unsafe permissions.' >&2
                exit 65
            fi
            old_version=$("$bin" --version 2>/dev/null) || old_version=''
            old_sha=$(sha256sum -- "$bin")
            old_sha=${old_sha%% *}
            if [ "$old_sha" = "$expected" ] && [ "$old_version" = "$version" ]; then
                if [ -z "$manifest" ] || { [ -f "$manifest" ] &&
                    grep -Fxq "version=v${version#v8-ci }" "$manifest" && grep -Fxq "sha256=$expected" "$manifest"; }; then
                    rm -f -- "$state/new"
                    rmdir -- "$state"
                    trap - EXIT HUP INT TERM
                    printf '%s\n' "$version"
                    exit 0
                fi
            fi
            cp -a -- "$bin" "$state/previous"
            had_bin=1
            owner=$(stat -c '%u:%g' -- "$bin")
            [ "$(stat -c '%u:%g' -- "$state/new")" = "$owner" ] || chown -- "$owner" "$state/new"
            chmod -- "$mode" "$state/new"
            [ "$(stat -c '%u:%g' -- "$state/new")" = "$owner" ]
        fi
        if [ -n "$manifest" ]; then
            if [ -f "$manifest" ]; then
                cp -a -- "$manifest" "$state/previous.properties"
                had_manifest=1
                cp -a -- "$manifest" "$state/new.properties"
            else
                install -m 0644 /dev/null "$state/new.properties"
            fi
            printf 'version=v%s\nsha256=%s\n' "${version#v8-ci }" "$expected" > "$state/new.properties"
        fi
        changed=1
        mv -Tf -- "$state/new" "$bin"
        [ "$("$bin" --version)" = "$version" ]
        printf '%s  %s\n' "$expected" "$bin" | sha256sum --check --status
        if [ -n "$manifest" ]; then mv -Tf -- "$state/new.properties" "$manifest"; fi
        printf '%s\n' "$version"
        """;
}
