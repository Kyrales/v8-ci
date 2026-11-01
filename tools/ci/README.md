# Self-hosted CI для v8-ci

GitHub Actions собирает `Kyrales/v8-ci` на двух runners в локальной сети:

- Linux runner на `homelander` собирает GNU и musl без Docker.
- Windows runner в VM 207 на Proxmox-узле `longer` собирает приложение и GUI.
  Он работает под `ci-build` через Task Scheduler и регистрируется на одно задание
  с параметрами `--ephemeral --disableupdate`.

Controller на `homelander` включает Windows VM по запросу workflow и штатно
выключает её после 15 минут простоя. Артефакты хранятся на `homelander`;
GitHub хранит журналы, статусы заданий и опубликованные релизы.

## Файлы

| Файл | Назначение |
| --- | --- |
| `controller.py` | Управление Windows VM и сессиями runner |
| `artifacts.py` | Передача, проверка и удаление артефактов |
| `guest-control.ps1`, `guest-session.ps1` | Приём команд controller и запуск Windows runner |
| `install-homelander.sh`, `install-windows.ps1` | Установка служб и инструментов сборки |
| `controller.example.json`, `windows-tools.example.json` | Примеры настроек и версий инструментов |
| `units/` | Службы systemd и таймер очистки |

## Установка

Установщики привязаны к `homelander`, VM 207 и отдельному тому
`/srv/v8-ci-artifacts`. Перед запуском проверьте адреса, идентификаторы тома,
версии инструментов и контрольные суммы в скриптах и примерах настроек.

`install-homelander.sh` запускается от root. Он создаёт учётные записи,
устанавливает инструменты сборки, SFTP и службы systemd. Linux runner нужно
зарегистрировать отдельно; установщик не включает новые службы.
Копии `controller.py` и `artifacts.py` устанавливаются в `/opt/v8-ci-infra`.
Настройки controller находятся в `/etc/v8-ci-controller/config.json`.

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
