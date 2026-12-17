# Конфигурация

Рабочий образец — [v8ci.example.yaml](../v8ci.example.yaml). Неизвестные поля отклоняются, что
помогает найти опечатки до запуска.

## Верхний уровень и профили

```yaml
version: 1
project: v8project.yaml
default_profile: file
default_pipeline: ci
profiles: {}
prepare: {}
pipelines: {}
allure: null
gitflic: null
telegram: null
```

Поддерживается только `version: 1`. `project` разрешается относительно каталога YAML; по
умолчанию это `v8project.yaml` в том же каталоге. Это одинаково работает для абсолютного пути
к config и обычного production-вызова `--config v8ci.yaml`: каталог config сначала приводится к
абсолютному host path. `executor` и `infobase` можно задать наверху, а профиль может
заменить каждый блок. После объединения нужны оба. `--profile NAME` имеет приоритет над
`default_profile`; выбранный профиль должен существовать.

## Исполнитель

```yaml
executor:
  type: local
  env: [V8_CI_LICENSE]
```

```yaml
executor:
  type: docker
  image: registry.example/onec@sha256:...
  env: [V8_CI_LICENSE]
  mounts:
    - source: C:\ci-data
      target: /ci-data
      read_only: true
```

Имена `env` должны быть разрешены политикой и существовать. Источник mount должен находиться
под одним из `mount_roots`; target — абсолютный нормализованный путь контейнера. Фиксируйте
image по digest. В обычном Docker-режиме проект монтируется read-only, каталог запуска — read-write.
На Windows при подготовке файловой базы `v8.prepare` создаётся временный Docker
volume: исходники и явные входы копируются в него, а содержимое `workPath` с
runner-выходами исключается. Seed базы и `prepare.migration.close_epf`
сохраняются даже когда находятся внутри `workPath`.

## Образ SonarScanner

`sonar.scanner.image` принимает имя, тег или ссылку с полным дайджестом.
Например, `registry.example:5000/tools/sonar-scanner:ci`. Образ должен быть
доступен в выбранном Docker context. v8-ci определяет локальный ID и
использует его при запуске контейнера. Для повторения одной и той же сборки
на разных исполнителях можно по-прежнему указать `@sha256:…`.

## Информационная база

```yaml
infobase:
  type: file
  seed: ${V8_CI_FILE_SEED}   # .1CD или .dt; поле можно опустить для пустой базы
  user: Admin
  password: ${V8_CI_1C_PASSWORD}
```

`image:/opt/seeds/base.dt` означает seed внутри Docker-образа и допустим только с Docker.
Обычный относительный путь считается от YAML. Исходный seed не изменяется.

Серверный вариант требует заранее выделенных Ref:

```yaml
infobase:
  type: server
  seed: ${V8_CI_SERVER_SEED}
  server: onec.example
  ras_port: 1545             # optional; default 1545
  user: ${V8_CI_1C_USER}
  password: ${V8_CI_1C_PASSWORD}
  dbms:
    kind: postgresql       # или mssql
    server: postgres.example
    user: ${V8_CI_DB_USER}
    password: ${V8_CI_DB_PASSWORD}
  databases:
    prepare: project_ci_prepare
    yaxunit: project_ci_yaxunit
    va: project_ci_va
  locks:
    mode: local            # по умолчанию в схеме shared; при shared в SSH и Allure требуется абсолютный путь Linux из approved_shared_lock_roots
    root: build/locks
    timeout: 30s
```

`server` задаёт host 1С и optional порт кластера (default 1541). RAS работает на том же
host; отдельное поле `ras_port` задаёт только его порт и по умолчанию равно `1545`.
Адаптер получает UUID кластера через `rac cluster list`, UUID баз через
`rac infobase summary list`, затем использует native `infobase update` и
`session list/terminate`.

Также доступен `cluster_auth: { user, password }`. Typed credentials добавляются к
RAC-вызовам после discovery как `--cluster-user`/`--cluster-pwd`, с redaction diagnostics.
RAC и Designer идут через выбранный executor, поэтому Docker получает container paths.
Поля server `user`/`password` применяются не только к effective-конфигурации `v8-runner`:
прямой `/DumpIB` и первая попытка `/RestoreIB` получают их как `/N` и `/P`. Если новая
пустая база ещё не содержит пользователя, restore один раз повторяется без application
credentials; dump остаётся аутентифицированным. Пустой пароль означает вход без пароля:
аргументы `/P` и `--infobase-pwd` в этом случае не передаются. Значения credentials входят
в общий redaction set.
Для каждой назначенной server-базы private effective config полностью заменяет DBMS contract:
`kind`, `server`, `name`, `user`, `password`. Поэтому `v8-runner` не может случайно использовать
имя или credentials исходной базы из проектного `v8project.yaml`.
Image-scoped seed передаётся файловому провайдеру в Docker execution scope. Для
server используются назначенные Ref, lock/dirty-marker lifecycle и операции RAC; для image seed
копирование идёт внутри execution image. Реальный read-only preflight проверен на трёх
выделенных Ref; destructive acceptance пройден на актуальном DT-образе с headless entrypoint.

Во всех профилях Vanessa исходный VAParams не изменяется: `v8-ci` создаёт private-копию внутри
каталога попытки, включает Allure и задаёт оба каталога выгрузки абсолютным executor-mapped
путём внутри writable private-каталога. Это сохраняет запись результатов при read-only mount
проекта и совпадает с путём, из которого `v8-ci` публикует отчёт. После регистрации результатов
private-каталог удаляется. В server-профиле TestManager дополнительно запускается с
`/UseHwLicenses-`, а тот же параметр добавляется дочерним TestClient в private-копии.

## Подготовка

```yaml
prepare:
  migration:
    close_epf: tools/close.epf
    timeout: 20m
    use_hw_licenses: false
  after:
    - command: tools/post-prepare.exe
      args: [--check]
      cwd: .
      env: [V8_CI_TOOL_TOKEN]
      timeout: 30s
```

`after` запускает команду напрямую, без shell. Единицы времени: `ms`, `s`, `m`, `h`.

## Конвейеры и шаги

Конвейер можно записать списком шагов в версиях 1 и 2. Расширенная форма версии 2 использует список `steps` и необязательное `description`. Задайте каждому шагу `id` и перечислите в `needs` идентификаторы этапов, завершения которых он ждёт.

Базы для серверного запуска берутся из `infobase.databases` выбранного профиля. Имена в `databases.va` разделяются запятыми и соответствуют порядку шагов `v8.test.va` во всём конвейере. Например, `va: ",ci_va2"` оставляет первое назначение пустым и закрепляет `ci_va2` за вторым потоком, в том числе при его выборочном запуске. Для существующих схем по-прежнему читается `block`. Сохранённые в шагах `database`, `databases_by_profile` и `legacy_va_index` не переопределяют профиль.

```yaml
pipelines:
  ci:
    - v8.prepare
    - v8.test.yaxunit
    - v8.test.va
    - report.publish
```

Встроенные шаги: `v8.prepare`, `v8.test.yaxunit`, `v8.test.va`, `report.publish`, `v8.make.cf`, `v8.make.cfe`,
`release.publish`, `notify.send`.

Расширенная запись:

```yaml
- step: v8.test.yaxunit
  timeout: 20m
  retry: 1
```

Соседние шаги `v8.test.va` образуют один параллельный блок. Для каждого шага
создаётся отдельная копия подготовленной базы и отдельный контейнер Docker:

```yaml
pipelines:
  ci:
    - v8.prepare
    - step: v8.test.va
      timeout: 15m
      tag: "Закупки,Продажи"
    - step: v8.test.va
      timeout: 10m
      untag: "Дымовые"
    - step: v8.test.va
      timeout: 10m
      tag: "Дымовые"
      untag: "Продажи" # при пересечении tag имеет приоритет
    - report.publish
    - v8.cleanup
```

Другой этап между шагами `v8.test.va` запрещён: он разрывает блок. После завершения
всех групп следующий этап получает общий барьер. Ошибка или таймаут одной группы не
отменяет остальные; `report.publish` собирает доступные результаты после безопасной
очистки. Локальный исполнитель выполняет тот же блок последовательно.

В серверном режиме укажите базы VA в порядке этапов выбранного pipeline:

```yaml
infobase:
  databases:
    prepare: project_ci_prepare
    yaxunit: project_ci_yaxunit
    va: "project_ci_va_1,project_ci_va_2,project_ci_va_3"
```

У выбранных этапов должны быть непустые и разные имена баз. Лишние позиции профиля можно использовать в других конвейерах. При отсутствии `tag` и `untag` сохраняются
фильтры профиля; при отсутствии фильтров профиля запускается полный набор сценариев.

`retry` допустим только для двух тестовых шагов. Повтор начинается после подтверждённой
остановки ресурсов предыдущей попытки.

Произвольная команда:

```yaml
- step: exec
  command: tools/check.exe
  args: [--strict]
  cwd: .
  env: [V8_CI_TOOL_TOKEN]
  timeout: 2m
```

У `exec` обязательна `command`, а `retry` запрещён. У встроенного шага поля команды запрещены.

Production composition направляет `v8.prepare` в `PrepareStep` и `RunnerClient`, тестовые шаги —
в `TestStep`, `exec` — в прямой `ExecStep`, `v8.make.cf` и `v8.make.cfe` — в сборщики.
Шаги публикации используют настроенные адаптеры Allure, GitFlic, GitLab и Telegram.
Отсутствующая необязательная интеграция делает соответствующий шаг успешным no-op.
Pipeline `v8.make.cf → release.publish` можно запускать без `v8.prepare`: сборщик использует
отдельную пустую file-базу внутри каталога запуска и удаляет её при terminal cleanup. Такая база
не наследует `user`/`password` основной или server-ИБ: до загрузки конфигурации этих пользователей
в ней ещё нет. Настроенный timeout `v8.make.cf` ограничивает и `v8-runner push`, и `ibcmd save`.
Для EDT/IBCMD сборки save получает только run-confined `--data` и `--db-path`; наружные базы и
profile seed при выпуске CF не изменяются.

### Выпуск расширений

Добавьте `v8.make.cfe` в конвейер schema v2. В `extensions` перечислите точные имена
записей `EXTENSION` из эффективного `source-set` в `v8project.yaml`. При отсутствии
поля собираются все расширения, включая тестовые, если они перечислены в `source-set`.
Явный пустой список, дубликаты и неизвестные имена приводят к ошибке.

```yaml
pipelines:
  extensions:
    - step: v8.make.cfe
      extensions: [Колонтитулы]
      timeout: 6m
    - release.publish
  full_release:
    - v8.prepare
    - v8.make.cf
    - v8.make.cfe
    - release.publish
    - v8.cleanup
```

Шаг использует подготовленную файловую или серверную ИБ. В коротком конвейере он
создаёт временную файловую ИБ и загружает исходники Designer или EDT. Таймаут действует
на создание базы, загрузку и все выгрузки вместе. При локальном запуске на Windows
платформе могут потребоваться `TEMP` и `TMP`; при поиске EDT через `PATH` передайте
также `PATH`. Перечислите нужные имена в `executor.env` и в `allowed_env` политики.

Укажите `release.publish.gitlab` или `release.publish.gitflic` по действующим правилам.
CF, CFE и контрольные суммы прикрепляются к одному релизу. Скачиваемые CFE имеют
стабильные ASCII-имена. В ссылках релиза отображаются исходные имена расширений,
а в файле SHA-256 записано имя скачиваемого бинарника.

При разделении CI на задания `continue` читает собранные файлы из каталога того же
управляемого запуска на том же runner. В portable handoff бинарники не попадают.
Запуски с общим `durable_lock_root` публикуют релизы одного проекта по очереди.
Для runner с разными корнями блокировок сериализуйте публикацию одного проекта в CI.

## Переменные и политика хоста

`${NAME}` подставляет переменную окружения. Имя должно входить в `allowed_env`; секретные поля
и разрешённые значения попадают в набор редактирования. То же правило действует для имён в
`executor.env`: любое неразрешённое имя завершает validation до чтения environment. Политика
передаётся через `--policy` или `V8_CI_POLICY`. Её относительные пути считаются от каталога policy.

```yaml
allowed_env: [V8_CI_FILE_SEED, V8_CI_1C_PASSWORD]
mount_roots: [C:\ci-data]
approved_shared_lock_roots: [C:\ci-locks]
```

Без `--policy` или `V8_CI_POLICY` действует deny-all: переменные окружения,
монтирования, общие блокировки и live-публикации по умолчанию запрещены.

## Интеграции

Если Allure ещё не установлен, используйте [готовую Compose-схему API/UI](allure-docker.md)
с отдельным хранилищем истории и инструкцией подключения `report.publish`.

Доступны Allure (`allure`), GitFlic (`gitflic`), GitLab (`gitlab`) и Telegram (`telegram`). Поля Allure и GitFlic
показаны в [примере](../v8ci.example.yaml); Telegram использует `api_url`, `chat_id`, `token`,
`request_timeout`, `publish_mode`. Режимы:

- `disabled` — запрос не отправляется;
- `dry-run` — запрос не отправляется, сохраняется evidence;
- `live` — выполняется реальная публикация по настроенному HTTP или HTTPS URL.

`report.publish` использует Allure, `release.publish` — GitFlic или GitLab, `notify.send` — Telegram.
После `v8.make.cf` два отдельных файла загружаются без ZIP в Generic Package Registry, а
GitFlic Release получает ссылки на них: для запуска из ветки — `<project>_snap.cf` и
`<project>_snap.cf.sha256`. Теги `1.1.5.1`, `1_1_5_1`,
`v1.1.5.1` и `v1_1_5_1` дают одинаковую пару `1_1_5_1.cf` и
`1_1_5_1.cf.sha256`. Checksum содержит строку в формате `sha256sum` с фактическим именем CF.
Version tag становится package version `1.1.5.1`; для branch snapshot используется
детерминированная SemVer version `0.<decimal(first 6 commit hex)>.<decimal(next 6 commit hex)>`.
Разбиение сохраняет все 48 бит snapshot identity и не переполняет числовой компонент GitFlic.
Release не содержит
attachments: его description содержит две download-ссылки. Существующий Release с другим
description либо любыми attachments считается конфликтом и автоматически не изменяется.

`snapshot_retention` действует только для автоматических branch Release с тегами вида
`snapshot-<12 lowercase hex>`. Сохраняются текущий и ещё `N-1` новых snapshot; у более старых
удаляются legacy attachments, Release и соответствующий Git tag, а orphan snapshot-тег дочищается
следующим запуском. Version-tag Release retention не запускает. Для live-режима `token` — API
access token с REST write-правами и `REPOSITORY_WRITE`, а `registry_token` — отдельный transport
token с `WRITE_REGISTRY` и `READ_REGISTRY`. Если `registry_token` не задан, для обратной
совместимости используется `token`. API token передаётся Git только через окружение/`GIT_ASKPASS`.

`notify.send` прикладывает зарегистрированный emailable HTML и bounded diagnostics к одному
Telegram media group; при наличии только одного файла использует `sendDocument`, а без
вложений — `sendMessage`. Ошибка транспорта делает шаг уведомления инфраструктурно
неуспешным; ошибки тестов при штатной публикации обозначаются предупреждением `⚠️`.
При live-публикации Allure дополнительно экспортирует emailable HTML под тем же project-lock.
Успешный HTML регистрируется как `results/publications/report.publish/report.html`; отсутствие
или некорректный ответ фиксируется typed-состоянием `unavailable` и не отменяет уже созданный
Allure-отчёт. Токены храните в окружении.

## Частые ошибки

- Неизвестное поле, неверная версия, профиль или конвейер.
- Нет итогового `executor`/`infobase`; переменная запрещена либо отсутствует.
- Seed не существует, имеет неверное расширение или image-seed выбран для local.
- Mount выходит за root, target относительный или пересекается с системным mount.
- `retry` задан не тесту; поля `exec` смешаны со встроенным шагом.
- URL не является корректным HTTP/HTTPS base URL либо содержит credentials, query или fragment.

Перед `run` выполняйте `validate`, затем `plan`.

## Schema v2 и continuation policy

Schema v2 также поддерживает staged-запуск без привязки ядра к GitFlic/GitLab.
Первая job создаёт managed run. Следующие job продолжают его на том же
физическом runner по одноразовому bounded handoff:

```text
v8-ci run ci-develop --before report.publish --context context.json --handoff-out /srv/gitflic-runner/exports/v8-ci/412-v8-ci
v8-ci continue --handoff handoff-v8-ci --context context.json --through report.publish --handoff-out /srv/gitflic-runner/exports/v8-ci/412-report
v8-ci continue --context context.json --through v8.cleanup
```

`--before report.publish` выполняет этапы до отчёта с зависимостями из YAML,
включая все группы VA. Публикация остаётся следующей job. Этапы до границы
не должны зависеть от этапов за ней. `--through` по-прежнему выбирает указанный
этап и его зависимости; `--before` и `--through` взаимоисключаются.

Обычный локальный запуск остаётся одним процессом: `v8-ci run ci-develop --profile file`.


В v2 integrations вложены в `report.publish`, `release.publish` и `notify.send`. Конвейер с
`v8.prepare` заканчивается `v8.cleanup`. В коротком релизном конвейере `v8.cleanup`
опционален. GitFlic `snapshot_retention` принимает 1–100 и по умолчанию равен 5.
Полный пример находится в [v8ci.example.yaml](../v8ci.example.yaml).

Нормализованный `context.json` содержит `provider`, стабильный `project`, `pipeline_id`,
`commit_sha`, `ref_name`, `ref_kind` (`branch`/`tag`) и опциональные actor/source/URL. Эти поля
передаются явно; provider не читает `.git` и CI-specific environment.

Administrative policy для staged-запуска задаёт именованные `managed_state_roots`,
`ci_export_roots`, `durable_lock_root`, неизменный `runner_instance_id`, lease/caps и
`trusted_tool_roots` с pinned release manifest. Проектная конфигурация не может расширить эти
корни. Секреты задаются только ссылками `${ENV_NAME}`, разрешёнными через `allowed_env`.
# Синтаксическая проверка и зависимости этапов

Этап `v8.syntax` проверяет Конфигуратором обновлённую базу после `v8.prepare` через v8-runner. Это относится и к проектам с исходниками EDT; валидация исходников EDT — отдельная операция. Для каждой проверки создаётся отдельная база из подготовленного состояния.

Фрагмент `v8ci.yaml` для syntax параллельно цепочке YAxUnit → VA:

```yaml
version: 2
scheduling:
  max_parallel: 4
syntax:
  exception_file: tools/syntax-check-exception-file.txt
  modes:
    - thin-client
    - server
    - unreference-procedures
    - handlers-existence
    - empty-handlers
    - extended-modules-check
pipelines:
  ci:
    - v8.prepare
    - step: v8.syntax
      needs: [v8.prepare]
      timeout: 20m
    - step: v8.test.yaxunit
      needs: [v8.prepare]
    - step: v8.test.va
      needs: [v8.test.yaxunit]
    - report.publish
    - notify.send
    - v8.cleanup
```

Чтобы запускать все проверки одновременно, задайте VA `needs: [v8.prepare]`. Для нескольких VA-групп укажите одинаковый `needs` во всех строках VA. Группы занимают слоты общего лимита `scheduling.max_parallel`. Значение 1 выполняет проверки последовательно. Старые конфигурации без `needs` сохраняют прежний порядок выполнения.

`needs` ожидает **завершения**, включая ошибку, указанного этапа. Обязательные условия сохраняются: проверки требуют успешной подготовки, CF — успеха всех проверок, отчёт — завершения всех проверок, очистка — завершения активных операций. `needs: []` не отменяет эти условия. Поле поддерживается у встроенных этапов; `exec` остаётся последовательным барьером. Неизвестные имена и циклы отклоняются при построении плана.

Путь `syntax.exception_file` отсчитывается от основного файла `v8ci.yaml` и должен оставаться внутри каталога проекта. Каждая непустая строка — буквальный фрагмент известной диагностики: сравнение учитывает регистр и нормализует пробелы; регулярные выражения не используются. Файл фиксируется при создании запуска. Исключения не превращают технический сбой runner в успешную проверку.

`modes` можно опустить: используется показанный набор. Пустой список запрещён. Для server-профиля добавьте уникальное имя `infobase.databases.syntax`, отличное от prepare, YAxUnit и всех VA-баз. Для file-профиля отдельная копия выделяется автоматически.

Результаты syntax, YAxUnit и всех VA-групп включаются в один Allure. Для каждого этапа используется последняя завершённая попытка; диагностические журналы не считаются тестами. Ошибка syntax блокирует CF и релиз. После безопасного завершения процессов отчёт доступен и при ошибке проверки.

В GUI доступны разделы «Конвейер» и «Базы и профили»; параметры тестов редактируются в файлах проекта. Экран запуска показывает граф зависимостей; выбор узла переключает журнал этапа. VA-группы можно раскрыть. Узлы отчёта, уведомления и очистки отображаются по фактическому плану.

### Проверка TLS при публикации GitLab

Для встроенной публикации GitLab доступен необязательный параметр:

```yaml
release:
  publish:
    gitlab:
      # Остальные параметры подключения GitLab остаются обязательными.
      insecure_skip_tls_verify: true
```

По умолчанию значение `false`: проверяются сертификат сервера и его имя.
Только явное булево `true` отключает эти проверки для HTTP-клиента публикации
GitLab; шифрование HTTPS сохраняется. Это допускает подмену сервера и перехват
токена. Используйте параметр только для явно доверенного окружения.
Настройка сохраняется в snapshot и применяется после staged handoff.
GitFlic, Allure и Telegram продолжают проверять TLS; в секции GitFlic этот
параметр запрещён. Ограничение origin, запрет redirect и таймауты сохраняются.
Для возврата к проверке удалите параметр или задайте `false`.

### Snapshot GitLab при повторной сборке

Для branch-pipeline GitLab автоматический Release получает тег
`snapshot-<12 знаков SHA коммита>-pipeline-<CI_PIPELINE_ID>`. Повторная сборка того же коммита
в новом pipeline публикуется отдельно, даже если CF/CFE не воспроизводятся побайтно.
Повтор запроса в том же pipeline использует тот же тег и проверяет неизменность файлов.
Version-tag Release сохраняет исходное имя тега. Старые snapshot без номера pipeline
продолжают учитываться существующей политикой `snapshot_retention`.
Правило GitFlic, описанное выше, этим изменением не меняется.


## Пользовательские данные v8-ci

GUI и CLI используют единый каталог текущего пользователя: `%USERPROFILE%\.v8-ci` на Windows и `~/.v8-ci` для CLI на Linux. Имя пользователя в приложении не зашито.

```text
.v8-ci/
  projects.json                  # локальные репозитории
  servers.json                   # серверы и привязки проектов
  local-images.json              # образы текущего ПК
  preferences/
    configuration-paths/
    formats/
    environments/                # сохранённые настройки окружений
    build-environments/
  security/
    secrets/                     # DPAPI CurrentUser на Windows
    policies/                    # включая policies/trust
    policy-trust/
  service/
    backups/                     # восстановление незавершённых сохранений
    operations/                  # реестр операций
    launches/                    # квитанции запусков CI
    history-mappings.json
    continuation/
    imports/
    image-files/                 # перенесённые ранее сохранённые файлы
    migration-v1/                # журнал миграции и исходные резервные копии
    workspaces/
      docker-operations/         # контексты с подготовленными копиями баз
      validation/                # CLI-проверки; данные при неподтверждённой очистке
  cache/
    downloads/                   # повторно загружаемые файлы
    temporary/                   # воспроизводимые временные данные
```

Содержимое `cache` можно удалить при закрытом v8-ci и отсутствии его работающих операций. Приложение создаст нужные каталоги заново. Для повторного скачивания потребуется доступ к источнику файлов; при офлайн-работе сохраните нужные дистрибутивы вне кэша. `service` и `security` целиком очищать нельзя.

При первом запуске GUI переносит старые данные из `%LOCALAPPDATA%\v8-ci-gui`, `%LOCALAPPDATA%\v8-ci\docker-operations` и прежнего `.v8-ci\launches`. Миграция выполняется до загрузки настроек окна. Исходные данные сохраняются, резервные копии и журнал находятся в `service/migration-v1`. После сбоя повторный запуск продолжает публикацию подготовленных данных. Конфликт или занятые данные останавливают запуск с сообщением, вместо загрузки пустых настроек. При наличии незавершённых операций сначала проверьте их в прежней версии GUI.

Миграция повторно шифрует окружения, привязанные к пути файла, адаптирует внутренние пути, пакеты восстановления и доверие к ранее одобренным политикам. Секреты остаются доступны только тому же пользователю Windows. Старые источники оставляются как резерв; после перехода используйте актуальный EXE, так как старая версия пишет по прежним путям.

Файлы настроек JSON записываются с отступами и читаемой кириллицей в UTF-8. Обязательное экранирование JSON сохраняется: `"F:\\Проекты"` представляет путь `F:\Проекты`. Вложенные строковые ключи идентичности проектов сохраняют свой совместимый формат.

Проектные конфигурации, результаты сборок, явно выбранные внешние каталоги, Docker-хранилище и SSH-ключи остаются на своих местах.


## Копирование настроек другого проекта

В разделе «Проект» нажмите «Копировать из другого проекта…», выберите папку источника и нажмите «Копировать». Кнопка сразу сохраняет результат; подготовка черновиков, ручные сопоставления и отдельное сохранение не требуются.

Переносятся конфигурации, связанные runner/VA-файлы, окружения запуска и сборки, секреты и подключения, настройки локальных образов и проектные привязки серверов. Неизвестные поля сохраняются. Внутренние пути адаптируются к назначению, внешние инструменты/дистрибутивы остаются по прежним путям; внешние файлы настроек получают собственные копии в `.v8-ci/copied-settings`. Для того же проекта Allure общий каталог блокировок остаётся общим, в том числе если задан через переменную окружения.

Результат и замечания записываются в `v8-ci-transfer-report.md` в корне назначения. Недостающие файлы, неоднозначные относительные пути и неподдерживаемые форматы перечисляются в отчёте без значений секретов; доступные настройки при этом сохраняются. Само копирование не запускает сборки, скрипты или публикацию. Доступы для скопированных настроек назначаются автоматически. Если переменная каталога блокировок Allure отсутствует, приложение назначает общий каталог в пользовательской `.v8-ci`; готовые значения источника сохраняются. После успеха кнопка меняется на «Закрыть».

Для защиты от прерывания записи используется временный зашифрованный журнал в `%USERPROFILE%/.v8-ci/service/project-copy/<идентификатор проекта>/<операция>`. После успешной записи журнал удаляется; если до копирования были несохранённые черновики, их защищённая резервная копия сохраняется. После прерывания следующий перенос или открытие проекта восстанавливает прежнее состояние, если файлы не изменены извне; при конфликте показывается путь сохранённого журнала. История запусков, leases и незавершённые операции источника не дублируются.
