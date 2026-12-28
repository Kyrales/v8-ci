# Конфигурация

Рабочий образец — [v8ci.example.yaml](../v8ci.example.yaml). Неизвестные поля отклоняются, что
помогает найти опечатки до запуска.

## Верхний уровень и профили

Для новых проектов используйте `version: 2`. Версия 1 поддерживается для
существующих конфигураций. В версии 2 интеграции сгруппированы по назначению
(`report.publish`, `release.publish`, `notify.send`), а конвейер с подготовкой
базы завершается шагом `v8.cleanup`.

```yaml
version: 2
default_profile: file
default_pipeline: ci
profiles:
  file:
    executor:
      type: local
    infobase:
      type: file
      seed: ${V8_CI_FILE_SEED}
pipelines:
  ci:
    - v8.prepare
    - v8.syntax
    - v8.cleanup
```

По умолчанию runner читает `v8project.yaml` рядом с `v8ci.yaml`. Другой путь
задаётся полем `project` относительно каталога конфигурации. Параметр `--profile`
имеет приоритет над `default_profile`. Профиль может переопределять общие блоки
`executor` и `infobase`. После объединения нужны оба.

## Исполнитель

```yaml
executor:
  type: local
```

```yaml
executor:
  type: docker
  image: registry.example/onec@sha256:...
  mounts:
    - source: C:\ci-data
      target: /ci-data
      read_only: true
```

Перечислите имена переменных из `executor.env` в `allowed_env` политики
и задайте их значения в окружении. Для монтирования выберите источник
в пределах `mount_roots` и задайте абсолютный путь внутри контейнера.
По умолчанию проект доступен только для чтения, каталог запуска — для записи.
Для воспроизводимой сборки укажите полный дайджест вместо `...`.
На Windows для [подготовки файловой базы](operations.md#подготовка-файловой-базы-в-docker-на-windows)
используется временный том.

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

`image:/opt/seeds/base.dt` указывает на исходную базу внутри Docker-образа.
Обычный относительный путь считается от YAML. Исходная база не изменяется.

Заранее выделите тестовые базы на сервере 1С.

```yaml
infobase:
  type: server
  seed: ${V8_CI_SERVER_SEED}
  server: onec.example
  ras_port: 1545             # необязательно, по умолчанию 1545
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
    mode: local            # по умолчанию в схеме shared; при shared в SSH требуется абсолютный путь Linux из approved_shared_lock_roots
    root: build/locks
    timeout: 30s
```

Укажите адрес кластера 1С (порт по умолчанию `1541`) и порт RAS на том же
сервере (по умолчанию `1545`). При необходимости добавьте `cluster_auth`
с полями `user` и `password`. Разделяйте учётные данные 1С, кластера и СУБД.
Выделите отдельные базы для подготовки и проверок. В Docker адреса должны
быть доступны из контейнера.

Для каждой попытки Vanessa создаётся отдельная копия VAParams с настроенной
выгрузкой Allure. Исходный файл не меняется.

## Подготовка

```yaml
prepare:
  migration:
    close_epf: tools/close.epf
    timeout: 20m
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

В серверном профиле задайте базы в `infobase.databases`. Имена в `va` идут
через запятую в порядке шагов Vanessa во всём конвейере. При частичном
запуске порядок сохраняется. Например, `va: ",ci_va2"` закрепляет базу
`ci_va2` за вторым потоком и оставляет первый без назначения.

| Назначение | Шаги |
| --- | --- |
| Подготовка и очистка | `v8.prepare`, `v8.cleanup` |
| Проверки | `v8.syntax`, `v8.test.yaxunit`, `v8.test.va`, `sonar.scan` |
| Сборка | `v8.make.cf`, `v8.make.cfe` |
| Отчёты, публикация и уведомления | `report.publish`, `release.publish`, `notify.send` |
| Внешняя команда | `exec` |

Расширенная запись:

```yaml
- step: v8.test.yaxunit
  timeout: 20m
  retry: 1
```

В короткой записи объедините соседние шаги `v8.test.va` в один блок.
В Docker каждый поток использует отдельную базу и контейнер.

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

Отчёт собирает доступные
результаты после завершения групп. Для настройки зависимостей между проверками
см. [пример с `needs`](#синтаксическая-проверка-и-зависимости-этапов).

В серверном режиме укажите базы VA в порядке этапов выбранного конвейера:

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

Для сборки CF без `v8.prepare` используется отдельная временная файловая
база. Укажите `v8.make.cf` перед `release.publish`.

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
управляемого запуска на том же runner. Пакет передачи не содержит бинарных файлов.
Запуски с общим `durable_lock_root` публикуют релизы одного проекта по очереди.
Для разных каталогов блокировок настройте очередь публикаций в CI.

## Переменные и политика хоста

Для подстановки переменной используйте `${NAME}`. Разрешите её имя в `allowed_env`.
Это правило действует и для переменных из `executor.env`. Передайте путь к политике
через `--policy` или `V8_CI_POLICY`. Относительные пути в политике отсчитываются
от каталога, где она находится.

```yaml
allowed_env: [V8_CI_FILE_SEED, V8_CI_1C_PASSWORD]
mount_roots: [C:\ci-data]
approved_shared_lock_roots: [C:\ci-locks]
```

Без политики запрещены подстановка переменных, дополнительные монтирования
и общие каталоги блокировок. Режим публикации проверяйте отдельно.

## Интеграции

Если Allure ещё не установлен, используйте [готовую Compose-схему API/UI](allure-docker.md)
с отдельным хранилищем истории и инструкцией подключения `report.publish`.

Доступны Allure (`allure`), GitFlic (`gitflic`), GitLab (`gitlab`) и Telegram (`telegram`). Поля Allure и GitFlic
показаны в [примере](../v8ci.example.yaml); Telegram использует `api_url`, `chat_id`, `token`,
`request_timeout`, `publish_mode`. Режимы:

- `disabled` — запрос не отправляется;
- `dry-run` — запрос не отправляется, результат пробной публикации сохраняется локально;
- `live` — выполняется реальная публикация по настроенному HTTP или HTTPS URL.

`report.publish` использует Allure, `release.publish` — GitFlic или GitLab, `notify.send` — Telegram.
### Релизы GitFlic

Для CF в Generic Package Registry загружаются два файла — конфигурация
и контрольная сумма SHA-256. В релизе размещаются ссылки на скачивание.
Для ветки используются имена `<project>_snap.cf` и `<project>_snap.cf.sha256`,
для тега `v1.1.5.1` — `1_1_5_1.cf` и `1_1_5_1.cf.sha256`.

Параметр `snapshot_retention` задаёт число сохраняемых автоматических релизов
веток (от 1 до 100, по умолчанию 5). Релизы по тегам версий сохраняются.

Для публикации используйте два токена. В `token` передайте токен API с правами
на запись REST и `REPOSITORY_WRITE`. В `registry_token` передайте токен
с правами `WRITE_REGISTRY` и `READ_REGISTRY`.

### Уведомления

Для Telegram задайте `notify.send.telegram`. Перед включением `live` проверьте
получателя и содержимое журналов, которые будут отправлены.

### Релизы GitLab

Для ветки создаётся тег `snapshot-<12 знаков SHA коммита>-pipeline-<CI_PIPELINE_ID>`.
Новая сборка того же коммита получает отдельный релиз. Повторная публикация
в том же конвейере проверяет неизменность файлов. Для релиза по тегу версии
используется исходное имя тега.

По умолчанию клиент GitLab проверяет сертификат и имя сервера при публикации.
Параметр `release.publish.gitlab.insecure_skip_tls_verify: true` отключает
обе проверки и создаёт риск перехвата токена. Для восстановления проверки
удалите параметр или задайте `false`.

## Синтаксическая проверка и зависимости этапов

Этап `v8.syntax` проверяет Конфигуратором обновлённую базу после `v8.prepare` через v8-runner. Это относится и к проектам с исходниками EDT; валидация исходников EDT — отдельная операция. Для каждой проверки создаётся отдельная база из подготовленного состояния.

### Пример конвейера с именованными этапами

В этом примере SonarQube анализирует исходники одновременно с подготовкой базы.
После подготовки параллельно выполняются синтаксическая проверка, YAxUnit
и два потока Vanessa. Имена в `needs` ссылаются на `id` этапов.

```yaml
version: 2
default_profile: file
default_pipeline: ci
profiles:
  file:
    executor:
      type: docker
      image: ${CI_IMAGE}
    infobase:
      type: file
      seed: image:/opt/onec-ci/base-ib/1Cv8.1CD
scheduling:
  max_parallel: 4
sonar:
  server_url: https://sonar.example.com
  scanner:
    image: sonarsource/sonar-scanner-cli:latest
pipelines:
  ci:
    steps:
      - id: prep
        step: v8.prepare
      - id: analysis
        step: sonar.scan
        needs: []
      - id: syntax
        step: v8.syntax
        needs: [prep]
        timeout: 20m
      - id: unit
        step: v8.test.yaxunit
        needs: [prep]
      - id: sales
        step: v8.test.va
        tag: Продажи
        needs: [prep]
      - id: purchases
        step: v8.test.va
        tag: Закупки
        needs: [prep]
      - id: finish
        step: v8.cleanup
```

Подставьте адрес SonarQube. Рядом с `v8ci.yaml` создайте `sonar-project.properties`
с ключом проекта, например `sonar.projectKey=example`. Задайте в окружении
`CI_IMAGE` и `SONAR_TOKEN`, разрешите оба имени в `allowed_env` политики.
Токен считывается из `SONAR_TOKEN` по умолчанию. Образ сканера должен быть
доступен в Docker отдельно от образа 1С. Проверьте план командой `v8-ci plan ci`.

Для запуска Vanessa после YAxUnit замените `needs: [prep]` на `needs: [unit]`
у обоих потоков. Каждая группа занимает один слот `scheduling.max_parallel`.
При значении 1 проверки выполняются по очереди.

`needs` требует завершения указанного этапа. Даже при `needs: []` проверки базы
ждут успешной подготовки. Ошибка синтаксиса блокирует сборку CF и выпуск.
Allure собирает результаты последней завершённой попытки каждой проверки,
включая все группы Vanessa. Очистка ждёт окончания активных операций.

Для файлового профиля копии создаются автоматически. При переносе примера
на серверный профиль укажите пять разных баз в `infobase.databases`.
Порядок имён в `va` соответствует потокам `sales` и `purchases`.

```yaml
databases:
  prepare: ci_prepare
  syntax: ci_syntax
  yaxunit: ci_unit
  va: "ci_sales,ci_purchases"
```

### Режимы синтаксической проверки

Без `syntax.modes` используется набор из примера ниже. Пустой список запрещён.
Добавьте блок на верхнем уровне YAML, если нужны свои режимы или исключения.

```yaml
syntax:
  exception_file: tools/syntax-check-exception-file.txt
  modes:
    - thin-client
    - server
    - unreference-procedures
    - handlers-existence
    - empty-handlers
    - extended-modules-check
```

Путь `syntax.exception_file` отсчитывается от `v8ci.yaml` и должен оставаться
внутри проекта. Каждая непустая строка — буквальный фрагмент сообщения.
Регистр учитывается, пробелы нормализуются. Маски и регулярные выражения
не поддерживаются. Изменения вступят в силу при следующем запуске.

## Запуск в нескольких заданиях CI

В версии 2 задания могут продолжать одну сборку на одном исполнителе.
Первое задание передаёт следующему пакет `handoff`. Укажите доступные
исполнителю пути из политики хоста.

```text
v8-ci run ci-develop --before report.publish --context context.json --handoff-out /srv/gitflic-runner/exports/v8-ci/412-v8-ci
v8-ci continue --handoff /srv/gitflic-runner/exports/v8-ci/412-v8-ci --context context.json --through report.publish --handoff-out /srv/gitflic-runner/exports/v8-ci/412-report
v8-ci continue --handoff /srv/gitflic-runner/exports/v8-ci/412-report --context context.json --through v8.cleanup
```

`--before report.publish` выполняет этапы до отчёта с зависимостями из YAML,
включая все группы VA. Публикацию выполняет следующее задание. Этапы до границы
не должны зависеть от этапов за ней. `--through` по-прежнему выбирает указанный
этап и его зависимости; `--before` и `--through` взаимоисключаются.

Если запуск сохранил `cleanup-pending` и квитанцию первого handoff, но
выходной каталог не появился, повторите экспорт с тем же бинарником и
CI-контекстом. Укажите исходную границу в `--through` и свободный путь
в `--handoff-out`. Команда сверяет пакет с квитанцией и сохраняет исходный
код завершения запуска. Затем передайте пакет обычному заданию публикации.

```text
v8-ci continue --context context.json --through report.publish --handoff-out /srv/gitflic-runner/exports/v8-ci/412-v8-ci
```

Нормализованный `context.json` содержит `provider`, стабильный `project`, `pipeline_id`,
`commit_sha`, `ref_name`, `ref_kind` (`branch`/`tag`) и опциональные actor/source/URL. Эти поля
передаются явно; provider не читает `.git` и CI-specific environment.

В разделе `continuation` политики хоста задайте `managed_state_roots`,
`ci_export_roots`, `durable_lock_root`, постоянный `runner_instance_id`,
`trusted_tool_roots` и ограничения передачи. Секреты задавайте ссылками
`${ENV_NAME}` и разрешите имена в `allowed_env`.

## Пользовательские данные v8-ci

GUI и CLI используют единый каталог текущего пользователя: `%USERPROFILE%\.v8-ci` на Windows и `~/.v8-ci` для CLI на Linux. Имя пользователя в приложении не зашито.

В `security` хранятся секреты и политики, в `service` — сведения об операциях,
резервные копии и данные восстановления. Не удаляйте эти каталоги целиком.
`cache` можно очистить после закрытия приложения и завершения всех операций.
Для автономной работы сохраните дистрибутивы отдельно.

## Копирование настроек другого проекта

В разделе **Проект** выберите **Копировать из другого проекта**, укажите
папку источника и нажмите **Копировать**. Изменения сохраняются сразу.

Вместе с конфигурацией переносятся связанные файлы runner и Vanessa, окружения,
секреты, подключения и привязки серверов. Проверьте права доступа и внешние
пути перед запуском. Список пропущенных файлов и предупреждения доступны
в `v8-ci-transfer-report.md` в корне проекта назначения.

### Разделительный шлюз

В расширенной схеме `version: 2` добавьте этап `gateway` в группу `prepare`, `checks` или `result`. В `needs` перечислите этапы, завершения которых он ждёт. В `success_of` можно оставить только те входы, чей успех влияет на решение. Если поле опущено, учитываются все входы. Пропущенный вход считается неуспешным. Ссылка на имя блока Vanessa охватывает все его потоки.

В схеме со шлюзами у обычного этапа может быть только один прямой выход. Добавьте шлюз, если из этапа нужно направить поток к нескольким целям. Явно заданный вход шлюза считается прямой связью даже при наличии пути через другой этап. Проверка схемы и запуск сообщают, у какого этапа есть лишние выходы и куда они ведут.

```yaml
version: 2
default_pipeline: ci
pipelines:
  ci:
    steps:
      - {id: prep, step: v8.prepare}
      - {id: unit, step: v8.test.yaxunit, needs: [prep]}
      - {id: gate1, step: gateway, phase: result, needs: [unit], then: [build, gate2]}
      - {id: build, step: v8.make.cf}
      - {id: gate2, step: gateway, phase: result, needs: [build], else: [notify]}
      - {id: notify, step: notify.send}
      - {id: cleanup, step: v8.cleanup}
```

В этой схеме при отказе первого шлюза из оставшихся этапов выполняется только очистка. Если сборка была допущена и завершилась ошибкой или была технически пропущена, второй шлюз выбирает уведомление. Чтобы второй шлюз проверял сборку после любой ветки первого, уберите `gate2` из `then` первого шлюза. Этап без условной связи ждёт свои зависимости и выполняется по общим правилам. Пустая ветка сама по себе не создаёт связи. Существующие требования к базе, артефактам и безопасной очистке действуют и внутри ветки.

Обычный этап может получить прямой переход с одного выхода шлюза и входы от этапов противоположного выхода. Для таких входов используются явные зависимости `needs`, в том числе через цепочку этапов, или стандартные зависимости `report.publish` от проверок. Например, если `then: [yaxunit]` и `else: [report]`, отчёт Allure выполняется один раз при обоих исходах шлюза. По «Да» он дожидается YAxUnit и остальных выбранных проверок. По «Нет» YAxUnit пропускается, и отчёт ждёт оставшиеся проверки. Если в выбранной ветке несколько входов, этап ждёт завершения каждого из них.
