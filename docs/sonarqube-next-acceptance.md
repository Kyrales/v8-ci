# Оставшиеся пробы SonarQube 0.1.19

Подготовлены 26.10.2026. Desktop и обе пробы dockerman выполнены после
подтверждений пользователя. Результаты — в sonarqube-acceptance-2026-10-26.md.
Команды ниже сохранены для воспроизводимости; повторно Execute без нужды не запускать.
Версия CLI 0.1.19, SHA256 Windows:
`a909b4226765b9e92cfacd88e501e6aaf3ac4da662e50087c084dff5da0a975d`.
Проект: отдельные checkout `v8_ci_gitlab`, commit
`c67d978e2abda1dd7b3ad6d4de8dc2e662b6c37d`, ветка develop.
SonarQube: `http://192.168.1.59:9000`, существующий приватный проект
`v8_ci_gitlab`, существующий project analysis token.

## 1. KyralesGun: локальный, IP не применяется

Подготовлено: `.superpowers/sdd/2026-10-26-sonarqube/windows-desktop`.
Последовательность в `examples/sonarqube/acceptance-windows.ps1 -Target Desktop`:

1. Проверить SHA CLI и commit подготовленного checkout.
2. Прочитать существующий project token через закреплённый OpenSSH только в память.
3. `docker --context desktop-linux info --format '{{.OSType}}'` — требуется linux.
4. `docker --context desktop-linux pull sonarsource/sonar-scanner-cli:12.3.0.4285_8.1.0@sha256:47956b669bf486bdad919e1cbd0533223515aa0b6d1d31763e5a3754942df6d7`.
5. В отдельном checkout установить scanner.transport=mount, затем copy и для каждого:
   `build/release/windows/v8-ci.exe --config <checkout>/v8ci.yaml --policy <probe>/policy.json --gui-events run ci-linux --profile file --only-stage sonar.scan --sonar-docker-context desktop-linux`.
6. Проверить свежий submitted result, source-volume только в Copy, cleanup=clean,
   отсутствие owned контейнеров/томов по nonce и токена в логе.
7. В finally восстановить YAML и прежние переменные процесса.

Запуск из `F:\1C\Projects\v8-ci`:

```powershell
.\examples\sonarqube\acceptance-windows.ps1 -Target Desktop -Execute
```

## 2. dockerman: 192.168.1.59

### Windows → удалённый Docker

Подготовлено: `.superpowers/sdd/2026-10-26-sonarqube/windows-dockerman`.
Выполнить проверки CLI/checkout, чтение project token, затем создать SSH-туннель:

```powershell
& 'C:\WINDOWS\System32\OpenSSH\ssh.exe' -F NUL -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o IdentitiesOnly=yes -o IdentityAgent=none -o PreferredAuthentications=publickey -o GlobalKnownHostsFile=NUL -o 'UserKnownHostsFile=C:/Users/Oleg/.codex/skills/docker/references/known_hosts' -o UpdateHostKeys=no -o ConnectTimeout=10 -i 'C:\Users\Oleg\.ssh\docker\ssh_dockerman' -N -o ExitOnForwardFailure=yes -L 127.0.0.1:23759:/var/run/docker.sock 'root@192.168.1.59'
```

Скрипт запускает этот собственный процесс скрыто. Порт должен быть свободен.
Создаёт временный context `v8-ci-sonar-acceptance-<GUID>` на
`tcp://127.0.0.1:23759`; активный context не меняет. Проверяет Linux Engine,
pull того же pinned image, запускает Windows CLI с `transport:auto` и
`--sonar-docker-context <временный context>`. Ожидается Copy: Windows checkout
не доступен daemon как локальный путь. Проверки результата/очистки те же.
В finally удаляет только созданный context, останавливает только собственный
SSH-процесс, восстанавливает YAML и env. Открытый Docker TCP на сервере не настраивает.

```powershell
.\examples\sonarqube\acceptance-windows.ps1 -Target Dockerman -Execute
```

### CLI внутри существующего runner

Discovery: running `v8-ci-runner:18.5.0`, ID
`fea3102a5cbfe8061de86de3ed96834c78770c7b6dd8667f907b3cd6a9520e6a`.
Bind `/srv/v8-ci-gitlab/work` → тот же путь; Docker socket подключён.

Подготовленный `invoke-acceptance-runner.ps1` упаковывает текущий release musl
и Python-пробу, проверяет hash архива и передаёт его в base64 через следующий
полный вызов (payload из файла). Заменяется только тестовый CLI в отдельном
каталоге приёмки, установленный `/srv/v8-ci-gitlab/tools/v8-ci` не меняется:

```powershell
$payload | & 'C:\WINDOWS\System32\OpenSSH\ssh.exe' -F NUL -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o IdentitiesOnly=yes -o IdentityAgent=none -o PreferredAuthentications=publickey -o GlobalKnownHostsFile=NUL -o 'UserKnownHostsFile=C:/Users/Oleg/.codex/skills/docker/references/known_hosts' -o UpdateHostKeys=no -o ConnectTimeout=10 -i 'C:\Users\Oleg\.ssh\docker\ssh_dockerman' 'root@192.168.1.59' 'bash -se'
```

Payload: `set -euo pipefail; umask 077`, hostname/root guard,
`cd /srv/v8-ci-gitlab/work/sonar-acceptance-20261026`, проверить существующие
token/policy, записать `runner.tar.gz`, проверить SHA256, `tar -xzf runner.tar.gz`,
`chmod 755 v8-ci`, выполнить `python3 acceptance-runner.py`.
Полный проверяемый код — в examples/sonarqube. Evidence содержит SHA тестового CLI.

Python проверяет ID running runner и commit, читает существующий token в env,
в отдельном checkout временно убирает исключённый `.env.example` и даёт
UID1000 доступ на обход build; восстанавливает оба в finally. Запускает:

```text
docker exec --user 0 --workdir /srv/v8-ci-gitlab/work/sonar-acceptance-20261026/checkout --env SONAR_TOKEN --env CI_COMMIT_BRANCH=develop --env V8_CI_DOCKER=docker fea3102a5cbfe8061de86de3ed96834c78770c7b6dd8667f907b3cd6a9520e6a /srv/v8-ci-gitlab/work/sonar-acceptance-20261026/v8-ci --config /srv/v8-ci-gitlab/work/sonar-acceptance-20261026/checkout/v8ci.yaml --policy /srv/v8-ci-gitlab/work/sonar-acceptance-20261026/policy.json --gui-events run ci-linux --profile file --only-stage sonar.scan
```

Значение token отсутствует в argv. Проверки: submitted, cleanup=clean,
Mount без source-volume, отсутствие owned ресурсов и токена в логе.
Evidence: `runner-mount.json`, `runner-mount.log` в приватном тестовом каталоге.

```powershell
.\examples\sonarqube\invoke-acceptance-runner.ps1 -Execute
```

## Чтение существующего token (оба Windows-варианта)

Результат присваивается переменной, не выводится и не сохраняется на Windows:

```powershell
$secretJson = & 'C:\WINDOWS\System32\OpenSSH\ssh.exe' -F NUL -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o IdentitiesOnly=yes -o IdentityAgent=none -o PreferredAuthentications=publickey -o GlobalKnownHostsFile=NUL -o 'UserKnownHostsFile=C:/Users/Oleg/.codex/skills/docker/references/known_hosts' -o UpdateHostKeys=no -o ConnectTimeout=10 -i 'C:\Users\Oleg\.ssh\docker\ssh_dockerman' 'root@192.168.1.59' 'cat /srv/v8-ci-gitlab/work/sonar-acceptance-20261026/analysis-token.json'
```

## Эффекты и восстановление

Четыре новых анализа одной ветки обновят её результат в SonarQube. Возможны
нагрузка CPU/RAM, скачивание image, новые scanner cache volumes. Контейнеры
и рабочие тома принадлежат отдельным nonce и очищаются CLI; cache сохраняется.
Root используется для SSH и runner-пробы; scanner остаётся UID1000.
При ошибке следующий сценарий не запускать: сначала read-only диагностика.
Если cleanup uncertain — сохранить evidence и выполнить отдельную сверку,
не применять массовое удаление ресурсов. Установленный runner CLI, его
конфигурация и рабочие checkout текущих jobs не изменяются.

GitLab push, установка переменной GitLab и запуск pipeline в этот пакет не входят.
