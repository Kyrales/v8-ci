# Self-hosted CI для v8-ci

GitHub Actions собирает `Kyrales/v8-ci` на двух runners в локальной сети:

- Linux runner на `homelander` собирает GNU и musl в контейнере
  `github-runner` под непривилегированным пользователем.
- Windows runner в VM 207 на Proxmox-узле `longer` собирает приложение и GUI.
  В действующей общей установке он работает под `ci-v8-ci-build` через Task Scheduler и регистрируется на одно задание
  с параметрами `--ephemeral --disableupdate`.

Controller на `homelander` включает Windows VM по запросу workflow и штатно
выключает её после 15 минут простоя. Артефакты хранятся на `homelander`;
GitHub хранит журналы, статусы заданий и опубликованные релизы.

Workflow `windows-gui` запускается при push в `main`, `feature/**` и `fix/**`
при изменении файлов из его paths-фильтра, а также вручную для разрешённых веток.
Создание и обновление PR не запускают отдельный workflow.
Контроллер разрешает push `fix/**` только для `Kyrales/v8-ci`; ограничения
ручного запуска и проверка происхождения PR сохраняются. `portable` запускается
по тегам `v*` или вручную; обычный push ветки его не запускает.

Оба workflow используют общую группу `v8-ci-self-hosted-build`: одновременно
выполняется один полный запуск, включая освобождение Windows VM. Остальные
ожидают в очереди (`queue: max`, до 100 ожидающих запусков); выполняющийся запуск
не отменяется новым push. Этапы связаны через `needs`, а Linux-матрица
`portable` ограничена `max-parallel: 1`, поэтому GNU и musl собираются по очереди.

Windows-задания используют `actions/checkout@v5` с `persist-credentials: false`.
В v6 очистка credentials передаёт Windows-путь как регулярное выражение в Git,
что приводит к `invalid pattern`; v5 удаляет настройку по ключу без этого пути.

## Файлы

| Файл | Назначение |
| --- | --- |
| `controller.py` | Управление Windows VM и сессиями runner |
| `artifacts.py` | Передача, проверка и удаление артефактов |
| `guest-control.ps1`, `guest-session.ps1` | Приём команд controller и запуск Windows runner |
| `install-homelander.sh`, `install-windows.ps1` | Установка служб и инструментов сборки |
| `controller.example.json`, `windows-tools.example.json` | Примеры настроек и версий инструментов |
| `units/` | Службы systemd и таймер очистки |
| `runner-docker/` | Образ Linux runner, Compose, обновление и автозапуск |

## Установка

Установщики привязаны к `homelander`, VM 207 и отдельному тому
`/srv/v8-ci-artifacts`. Перед запуском проверьте адреса, идентификаторы тома,
версии инструментов и контрольные суммы в скриптах и примерах настроек.

`install-homelander.sh` запускается от root. Он создаёт учётные записи,
устанавливает инструменты сборки, SFTP и службы systemd. Linux runner нужно
зарегистрировать отдельно; установщик не включает новые службы.
Копии `controller.py` и `artifacts.py` устанавливаются в `/opt/v8-ci-infra`.
Настройки controller находятся в `/etc/v8-ci-controller/config.json`.

На действующем homelander Linux runner перенесён в Docker Compose:
`/opt/v8-ci-runner-docker/compose.yaml`, образ
`local/github-runner:latest`. Прежняя служба
`v8-ci-linux-runner.service` отключена. `v8-ci-runner-docker.service`
запускает Compose после Docker, controller и подключения тома артефактов.
Controller и retention продолжают работать на хосте.
Подключение Merilo описано в [shared-vm207-deployment.md](shared-vm207-deployment.md),
разделение доступа и миграция артефактов — в [publication-isolation.md](publication-isolation.md).
Эти инструкции применяются поверх исходных установщиков ниже.

Dockerfile использует официальный `ghcr.io/actions/actions-runner:latest`
и добавляет зависимости сборки. Отдельного загрузчика runner нет.
Регистрация, Rust и рабочие
каталоги сохраняются в `/var/lib/v8-ci-worker`. Переменные UID/GID записаны
в `.env` deployment, значения берутся из учётной записи хоста.
Регистрацию runner нужно подготовить до первого запуска контейнера.

Обновление выполняйте после завершения workflows; во время переключения
не запускайте новые. Скрипт `runner-docker/update.sh`, установленный в
`/opt/v8-ci-runner-docker/update.sh`, проверяет отсутствие активной работы,
пересобирает образ с `--pull --no-cache` и пересоздаёт контейнер. Предыдущий
образ сохраняется с тегом `previous`; при неудачном запуске он возвращается.
Системные пакеты образа и версия runner обновляются вместе, Rust остаётся
зафиксированным требованиями workflow.

Для обновления с текущего административного Windows-компьютера:

```powershell
& 'C:\Windows\System32\OpenSSH\ssh.exe' -F NUL -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o IdentitiesOnly=yes -o IdentityAgent=none -o PreferredAuthentications=publickey -o GlobalKnownHostsFile=NUL -o 'UserKnownHostsFile=C:/Users/Oleg/.codex/skills/docker/references/known_hosts' -o UpdateHostKeys=no -o ConnectTimeout=10 -i 'C:\Users\Oleg\.ssh\docker\ssh_private' 'root@192.168.1.145' 'bash /opt/v8-ci-runner-docker/update.sh'
```

Пути к ключам в этой команде относятся к текущему административному ПК.
Контейнер использует сеть хоста, чтобы сохранить ограничение SFTP-ключа по
исходному IP `192.168.1.145`; дополнительных портов runner не слушает.
`RUNNER_MANUALLY_TRAP_SIG=1` обеспечивает передачу SIGTERM в listener.
Drop-in `runner-docker.conf` службы controller задаёт
`RuntimeDirectoryPreserve=yes`, сохраняя каталог bind mount при её перезапуске.
В контейнере нет Docker socket и ключей controller; root filesystem read-only.
Общий том артефактов подключён только для чтения; запись разрешена только
в `/srv/v8-ci-artifacts/staging/Kyrales_v8-ci`.

Для отката к службе сначала остановите Compose и отключите его unit автозапуска,
затем включите `v8-ci-linux-runner.service`. Одновременный запуск двух listener
с одной регистрацией недопустим. Закрытая резервная копия регистрации и старого
unit хранится на homelander в `/var/backups/v8-ci-runner/pre-docker-20261031/`.

`install-windows.ps1` запускается от администратора в PowerShell 7.
Он устанавливает инструменты, создаёт `ci-build` и `ci-control`, задачу
`V8CiRunnerSession` и SSH-доступ для controller. Параметр `-ToolchainOnly`
устанавливает только инструменты; `-SkipToolchain` пропускает их установку.

Для доступа нужны:

- GitHub App только для `Kyrales/v8-ci` с правами Actions read, Contents read,
  Metadata read и Administration write.
- Пользователь и токен Proxmox с `VM.Audit` и `VM.PowerMgmt` на `/vms/207`.
- SSH-ключ controller для `ci-control` и отдельные SFTP-ключи Linux и Windows.
  Ключи серверов должны быть закреплены в `known_hosts`.

Секреты controller хранятся в `/etc/v8-ci-controller/` и недоступны runner.
Учётная запись `v8-ci-artifacts` имеет только SFTP-доступ к тому артефактов.

При первом запуске оставьте `"mode": "observe"` в настройках controller.
Затем проверьте сборку, тесты и публикацию под `ci-build` без интерактивного входа.
После успешной проверки администратор создаёт маркер
`C:\ProgramData\V8CiRunner\toolchain-verified.json`, разрешающий запуск заданий.
Режим `power` сначала проверяйте с включённым maintenance.

## Управление

Команды выполняются на `homelander`. Для изменения maintenance и очистки
нужны права root или пользователя `v8-ci-controller`.

```sh
python3 /opt/v8-ci-infra/controller.py status
python3 /opt/v8-ci-infra/controller.py maintenance on
python3 /opt/v8-ci-infra/controller.py maintenance off
python3 /opt/v8-ci-infra/controller.py cleanup --dry-run
python3 /opt/v8-ci-infra/controller.py cleanup
```

Maintenance запрещает автоматическое выключение VM, но допускает новые задания.
Режим `observe` в `config.json` отключает команды питания и запуск новых сессий.
После изменения `mode` перезапустите `v8-ci-controller.service` и проверьте `status`.
Перед ручным выключением VM дождитесь завершения заданий и выхода процессов
`Runner.Listener` и `Runner.Worker`. При ошибке API или неизвестном состоянии
автоматическое выключение запрещено. Принудительное выключение не используется.

## Артефакты и повторные запуски

Артефакты лежат в `/srv/v8-ci-artifacts`. В SFTP доступны каталоги `/data`
с файлами и `/meta` с метаданными только для чтения. Путь к результатам и список
файлов выводятся в summary задания GitHub Actions.

Перед использованием файлов проверяются их принадлежность запуску, SHA коммита
и контрольные суммы. Повтор только упавших заданий может использовать результаты
предыдущей успешной попытки того же запуска. Если результаты отсутствуют,
повреждены или их нельзя однозначно определить, повторите workflow целиком.

Очистка удаляет артефакты завершённых заданий старше семи дней, если они больше
не нужны активным запускам. Перед ручной очисткой проверьте `cleanup --dry-run`.
Ежедневную очистку запускает `v8-ci-retention.timer`.

## Диагностика

На `homelander` проверьте вывод `status`, подключение тома артефактов и журнал:

```sh
journalctl -u v8-ci-controller.service
```

В Windows проверьте задачу `V8CiRunnerSession`, журнал OpenSSH Operational и
`C:\ProgramData\V8CiRunner\sessions\<id>\listener.log`.
Если сессия осталась без назначенного задания, controller требует ручного
восстановления. Включите maintenance, проверьте завершение заданий в GitHub
и отсутствие процессов runner. Сохраните копию SQLite перед исправлением
состояния; не удаляйте всю базу `/var/lib/v8-ci-controller/state.sqlite`.
Файл `requests/current.json` может содержать токен регистрации: не публикуйте его.

## Тесты

Из корня репозитория:

```sh
python3 -m unittest discover -s tools/ci/tests -v
```

```powershell
pwsh -NoProfile -File tools/ci/tests/Test-GuestControl.ps1
pwsh -NoProfile -File tools/ci/tests/Test-SessionCleanup.ps1
```

Часть Python-тестов работает только на Linux и пропускается на Windows.
После установки отдельно проверьте запуск VM из выключенного состояния,
сборку без входа пользователя, отмену и повтор заданий, передачу артефактов
и выключение после 15 минут простоя.
