# Домашние runners v8-ci

Управление Windows VM 207 на `longer` выполняет отдельный controller на
homelander. Linux worker собирает GNU/musl без Docker. Windows listener
регистрируется для одной сессии с `--ephemeral --disableupdate` и работает
под непривилегированным `ci-build` через Task Scheduler. Batch-запуск под
ci-build в Session 0 проверен. Автологин ci-admin пока включён по решению
пользователя; проверка после cold boot без входа пользователя отложена.

Спецификация и план находятся в `docs/superpowers/`. При первичном развёртывании
controller оставляют в режиме `observe`; прогоны проверяют в `power` с
`maintenance=true`, что запрещает автоотключение. После успешных jobs отдельно
проверяют полный idle900s с maintenance выключенным и следующий запуск VM из
очереди GitHub. Workflow опубликованы
в рабочей ветке для проверки self-hosted runners и LAN-хранилища.
Установленные бинарники сами по себе не означают готовность CI.

## Учётные записи и секреты

- GitHub App установлена только в `Kyrales/v8-ci`: Actions read,
  Contents read, Metadata read, Administration write. После изменения прав
  необходимо отдельно подтвердить их у установленной App.
- `v8-ci-controller` читает App PEM, VM-scoped Proxmox token и свой SSH-ключ
  из `/etc/v8-ci-controller/`, закрытого для worker и SFTP-пользователя.
- Proxmox user и split-token имеют `VM.Audit` и `VM.PowerMgmt` только на
  `/vms/207`. Запрещены hard stop и управление другими гостями/узлом.
- `ci-control` в Windows принимает только JSON фиксированного supervisor.
  `ci-build` не может менять supervisor, задачу, control key или readiness marker.
- `ci-admin` — отдельный административный вход по ключу; его ключи не выдаются CI.
- `v8-ci-artifacts` разрешён только SFTP внутри artifact volume. У Linux и
  Windows собственные ключи, ограниченные адресами источников.

Приватные ключи, installation tokens, registration tokens и пароли не сохраняют
в checkout, workflow environment или журналы. Службы не выполняют controller
из изменяемого checkout: доверенная копия устанавливается в `/opt/v8-ci-infra`.

## Установка

Перед исполнением установщиков нужны проверенные отдельные серверные runbooks:
инвентаризация, резервные копии, pinned SSH host keys, mount identity,
точные версии и hashes. Примеры JSON не содержат секретов.

`install-homelander.sh` готовит users, native toolchain, SFTP и systemd units;
он не регистрирует GitHub runner и не включает новые службы. Требует
предусмотренный отдельный том `/srv/v8-ci-artifacts`. Защита входа SFTP проверяет
mountpoint, source и ext4 fsid, поэтому при потере тома запись в rootfs запрещена.

`install-windows.ps1` запускается в PowerShell 7 от администратора. Он создаёт
accounts/ACL, выдаёт `ci-build` право пакетного входа, сохраняя прежних principals,
регистрирует задачу и настраивает fixed SSH command. Его Windows SSH shell —
PowerShell 7. В `-ToolchainOnly` задача и accounts не создаются; `-SkipToolchain`
позволяет отдельно установить supervisor после проверки toolchain.

Toolchain manifest проверяет SHA-256/SHA-512 и, где предусмотрено, Authenticode.
Обновления runner проверяются и устанавливаются в окно обслуживания: автоматическое
обновление listener отключено. Defender не выключается.

Маркер `C:\ProgramData\V8CiRunner\toolchain-verified.json` создаёт администратор
только после реальных batch Build/Test, publish и Packaging тестов с musl binary.
До этого supervisor возвращает `ready=false`. Недостаточно запустить проверки
из интерактивного административного терминала.

Успешные batch-тесты подтверждают toolchain, но не завершают приёмку runner.
Readiness marker не означает завершённую приёмку. Для пробных GitHub jobs он установлен по
batch evidence, controller работает с maintenance=true. AutoAdminLogon
автоматически не меняется.

Ручной dispatch из `fix/14_gitlab_prod` требует явного включения этой ветки в
root-controlled `github.trusted_dispatch_branches`. Controller проверяет,
что SHA запуска принадлежит истории разрешённой ветки; это сохраняет rerun
после её продвижения. Посторонний SHA и чужой repository не получают доверие.
Пустой список сохраняет прежнюю политику.

Для проверки питания и однозаданных сессий служит ручной `portable.yml`
с `smoke_only=true` на согласованной ветке `fix/14_gitlab_prod`. Он проверяет ci-build/Session 0,
Python/.NET и публикует небольшой отчёт в LAN. `hold_seconds` позволяет
проверить отмену назначенного задания, не повторяя сборку GUI. Workflow должен
быть явно добавлен в root-controlled jobs mapping; сам YAML доверия не выдаёт.

## Управление

Локально на homelander:

```sh
python3 /opt/v8-ci-infra/controller.py status
python3 /opt/v8-ci-infra/controller.py maintenance on
python3 /opt/v8-ci-infra/controller.py maintenance off
python3 /opt/v8-ci-infra/controller.py cleanup --dry-run
```

Maintenance и cleanup доступны root/controller; worker может использовать
ограниченные acquire/release/current-job/resolve-inputs RPC. Авторизация проверяет
UID Unix-соединения, а не supplied user/runner identity.

Перед ручным выключением VM включите maintenance и дождитесь terminal jobs и
подтверждённого отсутствия listener/worker. Unknown, ошибка API, неполный snapshot
или живой процесс запрещают автоматическое выключение. Используется graceful
shutdown; при его неудаче принудительная остановка не выполняется.

Непривязанная отменённая сессия остаётся включённой для диагностики. Нужны
проверка GitHub jobs, процесса listener и журнала сессии; повторная регистрация
не должна создавать второй listener. Online timeout сообщает проблему, но сам
controller не отменяет GitHub run.

Восстановление такой сессии выполняет администратор:

1. Оставьте maintenance включённым. Подтвердите terminal status run и всех его
   jobs через GitHub API; проверьте точное имя сохранённого runner и `busy=false`.
2. Удалите только эту регистрацию через GitHub API. Дождитесь штатного выхода
   listener: в журнале появятся удаление credentials/config и код выхода.
   Если он не выходит, оставьте VM включённой для диагностики.
3. Независимо проверьте отсутствие Runner.Listener/Runner.Worker и состояние
   Ready задачи V8CiRunnerSession. Файл consumed не доказывает выход процесса.
4. При полном GitHub snapshot без активных Windows jobs остановите только
   v8-ci-controller, сохраните backup SQLite и сбросьте только проверенную
   terminal unassigned session. Не удаляйте базу: leases, pins и terminal IDs
   должны сохраниться. Запустите controller и проверьте status перед новым job.

## Артефакты

Корень: `/srv/v8-ci-artifacts`; SFTP видит `/data` и доступный только для чтения
`/meta`. Manifest содержит repository/workflow, numeric run/attempt/job IDs,
target, source SHA, checkout SHA и hashes файлов. Для PR исходный SHA и SHA
checkout merge-коммита проверяются отдельно.

Windows читает карту фактически назначенного job через уникальное имя runner.
Bootstrap ждёт карту максимум 180 секунд. Acquire/release в workflow повторяются
до трёх минут: новый job может появиться раньше очередного API snapshot.
Повтор не расширяет доверие controller; постоянный отказ завершает job ошибкой.
Failed-only rerun может использовать
предыдущий успешный producer того же run/SHA; неоднозначность, текущий failed
producer или отсутствие проверенного manifest требуют полного rerun.

GitHub может копировать прежний успешный job в новую попытку с новым REST ID.
Controller сравнивает runner и время начала/завершения, сохраняет исходную
запись выполнения и её artifact path. Настоящий повторный producer не заменяется
старым успехом; при неполных метаданных копия не удаляется из рассмотрения.

Linux helper публикует локально; Windows helper использует SFTP и читает файлы
обратно для проверки hashes перед публикацией manifest. В summary выводятся LAN
path, repository/workflow, run/attempt/job, source/checkout SHA и проверенные имена
файлов. Удаление старше семи дней разрешено только для terminal producers без pins;
retention выполняется под общим lock controller. Сначала проверяйте dry-run.

Controller отслеживает завершение runs, использовавших artifact helper, отдельно
от потребности в питании Windows. Подтверждённые terminal job IDs сохраняются
в SQLite, поэтому retention работает после исчезновения run из текущего ответа
API и после перезапуска. Неполный ответ API блокирует cleanup.

## Проверки и диагностика

```sh
python3 -m unittest discover -s tools/ci/tests -v
```

```powershell
pwsh -NoProfile -File tools/ci/tests/Test-GuestControl.ps1
pwsh -NoProfile -File tools/ci/tests/Test-SessionCleanup.ps1
```

Linux filesystem проверки пропускаются на Windows; полный запуск нужен на Linux
под непривилегированной учётной записью. Проверки production readiness дополнительно
включают cold boot без входа пользователя, ephemeral session, реальный WPF/publish,
SFTP negative cases, overlap/cancel/rerun, API outage и graceful power cycle.

На homelander смотрите `journalctl -u v8-ci-controller.service`, статус RPC и
состояние mount. В Windows — Task Scheduler, `requests/current.json` только
административно (там временно может быть registration token), `sessions/*/listener.log`
и OpenSSH Operational. Не прикладывайте секретные файлы к issue.

После выхода run.cmd сам ci-build проверяет отсутствие Runner.Listener и
Runner.Worker, затем удаляет свой sessions/<id>/runner. При ошибке проверки,
блокировке файлов или reparse point каталог сохраняется с диагностикой.
listener.log остаётся в каталоге сессии. Административной очистки build-каталогов нет.

Installer не перезагружает SSH при неизменном snippet. Если ssh.socket активен,
изменение snippet отклоняется до записи: применение требует отдельной процедуры
оператора с проверкой доступа. Политика socket activation автоматически не меняется.

Maintenance запрещает выключение VM, но допускает новые сессии. Чтобы остановить
автоматическое создание сессий, переведите controller в mode=observe.

Rollback: mode=observe и maintenance, дождаться jobs, выключить только новые CI units/runner,
вернуть прежние workflow. VM и artifact volume автоматически не удаляются.
