# Поэтапный CI, prepared-база, release и cleanup в v8-ci v0.1.6

- **Статус:** проект спецификации для пользовательского review.
- **Целевая версия продукта:** `v0.1.6`.
- **Первый CI-адаптер:** GitFlic.
- **Следующий планируемый адаптер:** GitLab.
- **Тестируемый проект** `f:\1C\Projects\RT_VT\sppr_gitflic\` - его можно запускать для отладки

## 1. Цель

`v8-ci` должен выполнять один логический pipeline через несколько независимых jobs
CI-системы, чтобы GitFlic показывал реальные стадии `v8_ci`, `report_publish`,
`release`, `notify_send` и `cleanup`. После первого checkout последующие jobs не
клонируют и не обновляют репозиторий. Они продолжают тот же run по ограниченному
handoff и используют подготовленную шагом `v8.prepare` информационную базу.

Версия `v0.1.6` должна одновременно:

- разделить визуальные стадии GitFlic без повторного clone/fetch проекта;
- сделать `v8.make.cf` потребителем prepared-базы, а не новой пустой базы;
- добавить встроенный шаг `v8.cleanup` и управляемое сохранение баз для отладки;
- согласовать дерево настроек с именами `report.publish`, `release.publish` и
  `notify.send`;
- вернуть удобное человекочитаемое Telegram-сообщение;
- оставить ядро и handoff нейтральными к GitFlic, чтобы тот же контракт мог
  использовать будущий GitLab-адаптер.

## 2. Не входит в объём

- запуск GitLab pipeline и его live-приёмка в `v0.1.6`;
- передача репозитория, `1Cv8.1CD` или `.dt` через artifacts CI-системы;
- повторная подготовка базы как fallback при потере межэтапного состояния;
- сохранение CF в Telegram или вывод SHA-256 CF в Telegram;
- универсальный workflow-язык и произвольное ветвление pipeline;
- реализация SMTP/email-адаптера в `v0.1.6`;
- сохранение legacy snapshot publisher, который вызывает `git` в continuation job;
- изменение прикладного кода СППР или использование EDT-MCP.

## 3. Термины

- **Логический pipeline** — упорядоченный список шагов из `v8ci.yaml`.
- **CI job** — независимая задача GitFlic или GitLab.
- **Сегмент** — последовательная часть логического pipeline, выполняемая одной
  CI job.
- **Continuation** — продолжение существующего run следующим сегментом.
- **Handoff** — небольшой переносимый набор метаданных и зарегистрированных
  артефактов для continuation.
- **Managed state root** — административно разрешённый локальный каталог runner,
  в котором между jobs остаются run state и файловые базы.
- **Durable reservation** — сохраняемое между процессами владение prepared-базой.
- **Prepared-база** — результат `v8.prepare`, который используют тесты и
  `v8.make.cf`.

## 4. Логические pipelines

Конфигурация СППР сохраняет различие Linux и Windows:

```yaml
pipelines:
  ci:
    - step: v8.prepare
      timeout: 60m
    - step: v8.test.yaxunit
      timeout: 20m
      retry: 1
    - step: v8.test.va
      timeout: 20m
      retry: 1
    - report.publish
    - v8.cleanup

  ci-linux:
    - step: v8.prepare
      timeout: 60m
    - step: v8.test.yaxunit
      timeout: 20m
      retry: 1
    - step: v8.test.va
      timeout: 20m
      retry: 1
    - report.publish
    - notify.send
    - v8.cleanup

  ci-develop:
    - step: v8.prepare
      timeout: 60m
    - step: v8.test.yaxunit
      timeout: 20m
      retry: 1
    - step: v8.test.va
      timeout: 20m
      retry: 1
    - report.publish
    - step: v8.make.cf
      timeout: 60m
    - release.publish
    - notify.send
    - v8.cleanup

  release:
    - step: v8.prepare
      timeout: 60m
    - step: v8.make.cf
      timeout: 60m
    - release.publish
    - v8.cleanup
```

Смысл pipelines:

- `ci` — Windows CI без Telegram;
- `ci-linux` — обычный Linux CI;
- `ci-develop` — Linux CI ветки `develop` с формированием CF;
- `release` — отдельный release-запуск с обязательной собственной подготовкой.

Planner вводит обязательную artifact-зависимость
`v8.prepare(prepared-infobase) → v8.make.cf(release-archive) → release.publish`.
Pipeline с `v8.make.cf` без предшествующего `v8.prepare` либо с
`release.publish` без предшествующего `v8.make.cf` отклоняется при `validate` и
`plan` до выполнения.

Если перед `v8.make.cf` в том же pipeline выбраны тесты, make получает
дополнительный typed gate `AllSelectedTestsSucceeded`. При test failure CF и
snapshot не создаются, `v8.make.cf`/`release.publish` получают `skipped`, но
`notify.send` отправляет предупреждение, а `v8.cleanup` освобождает ресурсы. В
отдельном `release` тестов нет, поэтому make зависит только от успешного prepare.

## 5. Отображение в CI-системе

### 5.1 GitFlic

Обычная Linux-ветка:

```text
v8_ci → report_publish → notify_send → cleanup
```

Windows:

```text
v8_ci → report_publish → cleanup
```

Ветка `develop`:

```text
v8_ci → report_publish → release → notify_send → cleanup
```

Отдельный release:

```text
release → cleanup
```

Каждая отображаемая job выполняет реальный сегмент v8-ci. Пустые jobs,
дублирующие статусы уже выполненных шагов, запрещены.

Первая job получает checkout. Для всех continuation jobs GitFlic-адаптер задаёт:

```yaml
variables:
  GIT_STRATEGY: none
```

Jobs связываются через `needs`, а handoff публикуется как artifact с коротким
сроком хранения. Полный run root artifact-ом не объявляется.

GitFlic не имеет job-level `when: always`: `always` применяется только к
`artifacts:when`, а downstream `needs` требует успешной либо разрешённо упавшей
job. Поэтому промежуточные `v8_ci`, `report_publish`, `release` и `notify_send`
публикуют handoff с `artifacts: { when: always }` и имеют `allow_failure: true`
(либо поддерживаемый точный список exit codes после live-проверки версии GitFlic).
Каждая такая job сохраняет native/cumulative outcome в авторитетном RunStore и
handoff до возврата своего process exit.

Финальная `cleanup` не имеет `allow_failure`. После очистки она возвращает
cumulative outcome всего logical run: config/infra/cancel остаются ошибкой GitFlic
pipeline. Test-only exit `1` сохраняется в `run.json` и Telegram как `⚠️`, а
СППР-адаптер намеренно отображает его как успешный CI process exit `0`, сохраняя
принятую политику «ошибки тестов не ломают доставку отчёта». Это явное правило
адаптера, а не изменение native результата v8-ci.

`notify_send` выполняется после разрешённой ошибки предыдущего сегмента и при
инфраструктурной ошибке переходит в diagnostic-only режим. Полная отмена pipeline
может не запустить downstream job вообще; такой run остаётся reconciliation-
recoverable и очищается следующим invocation либо ручной cleanup-командой.

Статус и значок, записанные `notify.send`, относятся к результату на момент
уведомления и не включают ещё не выполненный `v8.cleanup`; финальный cumulative
статус GitFlic может стать ошибкой, если cleanup позднее завершится с exit `3`.

### 5.2 Будущий GitLab

Ядро v8-ci не читает GitFlic-специфичные имена environment. CI YAML преобразует
переменные своей системы в нормализованный invocation context:

- `provider` (`gitflic`, в будущем `gitlab`);
- стабильный project identity;
- pipeline ID и отображаемый pipeline number;
- logical job name;
- commit SHA и ref;
- pipeline source;
- actor name/login;
- pipeline URL, если CI его предоставляет.

Обязательны provider, project identity, pipeline ID, commit SHA и ref. Pipeline
number, source, actor, logical job name и URL optional; отсутствие optional-поля
не делает continuation невалидным. Stable project identity строится из
нормализованного CI server origin, namespace и project name, а не из
недокументированного UUID.

GitLab-адаптер сможет передать тот же context и использовать тот же handoff через
свои `artifacts`/`needs`, не меняя planner, RunStore, providers баз, публикацию,
уведомления или cleanup.

## 6. Команды сегментированного запуска

Публичный CLI получает две операции:

```text
v8-ci run <pipeline> --through <step> --handoff-out <directory>
v8-ci continue --handoff <directory> --through <step> --handoff-out <directory>
```

Точные требования:

1. `run` создаёт новый run и выполняет шаги от начала pipeline до указанного
   включительно.
2. `continue` не создаёт новый run, не запускает уже терминальные шаги и выполняет
   следующий непройденный участок до указанного шага.
3. `--through` принимает стабильный `StepId` полного plan. Для уникальных
   built-in шагов он совпадает с identity (`report.publish`); каждый `exec` получает
   identity `exec.<ordinal>`. Checkpoint — это ordinal frontier: сегмент выполняет
   только ещё не терминальные узлы YAML-prefix до target включительно. Planner
   отклоняет prefix, если он требует зависимость за frontier.
4. Первый `run` загружает project config из checkout, переводит его в canonical
   resolved snapshot и сохраняет snapshot в авторитетном local RunStore. Snapshot
   содержит логические resource IDs, canonical paths и ссылки на секреты, но не
   значения секретов. `continue` не загружает config из handoff и не требует
   checkout: он открывает canonical snapshot из managed state, заново разрешает
   только секреты и runtime capabilities, необходимые текущему сегменту, через ту
   же host policy. Relative project/EPF/exec paths не переопределяются каталогом
   распаковки handoff.
5. Полный JSON-план по-прежнему печатается в GitFlic и содержит все шаги, их
   зависимости, checkpoint и effective enabled/disabled state.
6. Сегмент не завершает lifecycle run до `v8.cleanup` либо до явной аварийной
   финализации.
7. Потеря handoff или managed state даёт exit code `3`; автоматический новый run,
   повторный prepare и повторный checkout запрещены.
8. Каждый handoff одноразовый: local RunStore хранит generation и случайный nonce.
   Stale, replayed или два конкурентных continuation с одной generation
   отклоняются до изменения state.

Для каждой generation RunStore хранит `attempt_id`, nonce и монотонное состояние:

```text
ready → claimed → executing → handoff-pending → exported
```

`claimed` создаётся compare-and-swap операцией. Повторный процесс с тем же
`attempt_id` может продолжить только незавершённую собственную попытку, а новый
attempt после истечения process lease сначала выполняет reconciliation. Crash в
`executing` восстанавливается по journal шагов; crash в `handoff-pending` повторяет
только атомарный export уже зарегистрированного результата. После `exported`
generation повторно исполнять нельзя. Окна lease и правила recovery задаются host
policy, а не project YAML.

`--handoff-out` принимает только каталог внутри отдельного CI export root,
разрешённого host policy. Перед записью проверяется no-follow вся цепочка родителей
(в Windows также junction/reparse points), generation публикуется через новый
временный sibling-каталог и atomic rename. Произвольный absolute output path из
project config запрещён.

CLI не содержит логики GitFlic или GitLab. CI-адаптер только выбирает границы
`--through` из известной конфигурации jobs.

## 7. Managed state и handoff

### 7.1 Managed state root

Run, который должен пережить границу jobs, создаётся не внутри ephemeral checkout,
а под локальным managed state root runner:

```text
<managed-state-root>/<project-id>/<pipeline-id>/<run-id>/
```

Каталог разрешается административной policy и не может быть расширен проектным
YAML:

```yaml
managed_state_roots:
  - /srv/gitflic-runner/state/v8-ci
runner_instance_id: homelander-linux-docker-145
```

Windows использует отдельный разрешённый absolute root. Все операции сохраняют
существующие no-follow, symlink/reparse, capability и atomic-publication гарантии
`RunStore`.

`runner_instance_id` — административно заданный immutable ID физического runner,
который не берётся из project YAML или недокументированной CI variable. Он входит
в canonical identity, handoff и reservation. Все jobs одного segmented run обязаны
попасть на runner с тем же ID. В GitFlic дополнительно требуется singleton tag:
один tag назначается ровно одному активному агенту. Tag маршрутизирует job, но не
считается доказательством identity. Совпадение tag при другом
`runner_instance_id` завершается до импорта handoff.

### 7.2 Состав handoff

Handoff содержит только whitelist:

- `handoff.json` с версией контракта и continuation checkpoint;
- `run.json` и `plan.json`;
- нормализованный несекретный CI context;
- manifest каждого переносимого файла с относительным путём, размером и SHA-256;
- зарегистрированные результаты YAxUnit и Vanessa Automation, необходимые
  `report.publish`;
- результат публикации и emailable HTML, необходимые `notify.send`;
- metadata зарегистрированного `release-archive`, необходимые уведомлению после
  `release.publish`: display name, размер, SHA-256 и provider result.

Handoff не содержит:

- checkout и `.git`;
- `prepared/1Cv8.1CD`;
- `.dt` или копии тестовых баз;
- scratch/staging, не являющиеся зарегистрированными переносимыми артефактами;
- Docker layers/volumes;
- токены, пароли и раскрытые environment values.

Сам ZIP release не входит в handoff: он остаётся в authoritative managed state на
том же физическом runner и открывается `release.publish` по resource ID из local
registry. Поэтому ограничение малого handoff не зависит от реального размера CF/ZIP
(в СППР архив уже может быть около 80 МиБ). Если в будущем появится transport между
разными runners, для release payload потребуется отдельный явно ограниченный
контракт; повышать общий лимит handoff нельзя.

Executable v8-ci и canonical config snapshot в handoff не входят. Continuation
использует административно установленный portable `v8-ci v0.1.6` из runner tool
root. Host policy задаёт `trusted_tool_roots` и pinned release manifest/checksum
вне handoff и project checkout. Bootstrap проверяет no-follow путь, владельца,
права/ACL, checksum/signature и exact product version; замена binary выполняется
оператором атомарно. Self-signed checksum из artifact не считается доверием.

Ошибка binary/bootstrap происходит до создания ресурсов: первая job в этом случае
завершается обычной ошибкой и не помечается `allow_failure`. После успешного
bootstrap v8-ci валидирует policy и минимальный CI context, затем создаёт minimal
invocation record в managed state и лишь после этого читает project config. Поэтому
ошибка YAML/plan уже имеет точную identity, попадает в cumulative outcome и может
быть завершена cleanup-job. Exact handoff contract version проверяется перед
импортом generation.

Managed RunStore является единственным источником истины для lifecycle, states,
plan, reservations и resource registry. Импортированный `run.json` служит только
диагностической копией и не может перезаписать local state. Handoff может добавить
только ожидаемые переносимые artifacts следующего generation после сравнения с
local registry.

Импорт сначала проверяет handoff schema version, provider-neutral identity, run ID,
pipeline ID, commit SHA, runner identity, file type, no-symlink, размер и SHA-256
всех файлов. Только после полной проверки допускается execution.

Для текущего СППР ожидаемый переносимый набор — единицы мегабайт. Контракт v0.1.6
ограничивает handoff 64 МиБ суммарно, 16 МиБ на файл и 2048 файлов. Handoff является
каталогом, v8-ci не распаковывает вложенные пользовательские архивы; diagnostics
ZIP проверяется отдельно своим существующим bounded-контрактом. Превышение любого
лимита не включает в handoff базы или весь run root, а завершает сегмент ошибкой.

Handoff schema, RunStore schema и config schema имеют независимые номера версий и
проверяются раздельно.

Canonical config snapshot хранит project-relative inputs уже разрешёнными против
исходного checkout root, но помечает их `project-bound`. Planner обязан доказать,
что continuation-сегмент не читает такие inputs; после первой job исходный checkout
считается dormant/unopened. Разрешены только RunStore resources, provider config и
policy capabilities текущего сегмента.

## 8. Durable reservation между jobs

In-memory lease и OS file lock недостаточны: процесс первой job завершается до
начала следующей. v8-ci добавляет durable reservation под административно
разрешённым lock root.

Reservation содержит project/pipeline/run/commit/runner identity, profile,
resource locator и lifecycle state. Создание и переходы выполняются под короткой
эксклюзивной OS-блокировкой и атомарной записью. Пока reservation активна:

- другой run не может получить ту же файловую prepared-базу;
- другой server run не может восстановить или обновить `sppr_ci_prepare`;
- continuation с другой identity не может использовать ресурс;
- `v8.cleanup` является единственным штатным владельцем освобождения.

Если `cleanup.enabled: false`, reservation и ресурсы остаются удержанными для
отладки и блокируют конфликтующий следующий run. Для явного завершения отладки
добавляется административная команда:

```text
v8-ci cleanup --run-id <uuid> [--root-id <policy-root-id>]
```

Она принимает только точный run ID, ищет state root исключительно в policy,
отказывается работать с активным process lease и не принимает raw filesystem path.
Если policy разрешает несколько roots, используется их административный ID.
Команды удаления всего state root нет. Автоматический TTL не вводится в `v0.1.6`:
сохранённый debug-контур удаляется только явной cleanup-командой оператора.

Для server session barrier действует отдельный durable intent. Он атомарно
записывается до `deny_sessions`, отмечает фазы `denied`, `quiesced`, `exported` и
удаляется только после успешного `allow_sessions`. `continue`, `v8.cleanup`, manual
cleanup и reconciliation следующего invocation сначала восстанавливают незакрытый
intent и снимают barrier. Это покрывает kill/power loss, при которых обычный
`finally` не выполняется.

## 9. Жизненный цикл файлового профиля

`v8.prepare` публикует обновлённую базу:

```text
prepared/1Cv8.1CD
```

Она остаётся в managed state до `v8.cleanup`. YAxUnit и Vanessa Automation
получают собственные копии, которые также регистрируются как database payloads
текущего run. Никакая из этих баз не входит в handoff CI.

Новый `v8.make.cf` для file profile:

1. требует зарегистрированный `PreparedInfobase::File` текущего run;
2. повторно проверяет path ownership, no-symlink, file type и database metadata;
3. сохраняет CF непосредственно из `prepared/1Cv8.1CD`;
4. не создаёт пустую базу;
5. не вызывает runner build и не перечитывает исходники проекта;
6. атомарно регистрирует `results/release.cf` с размером и SHA-256;
7. создаёт детерминированный ZIP с единственным `.cf`, регистрирует его display
   name, relative path, размер и SHA-256 как `release-archive`;
8. не удаляет prepared-базу: её удаляет только `v8.cleanup`.

Display name `release-archive` является единственным canonical-именем ZIP для
registry, публикации и уведомления. Оно строится из нормализованного имени проекта
и `ref_kind`: для запуска из ветки — `<project>-snapshot.cf.zip`, для запуска по
тегу — `<project>-<tag>.cf.zip` с заменой каждой точки в имени тега на `_`.
Например, тег `v1.1.1.2` проекта `sppr` даёт `sppr-v1_1_1_2.cf.zip`. Точное имя
Git-тега в release identity при этом не изменяется.

Детерминированность ZIP означает фиксированные имя единственного entry, порядок
записей, DOS timestamp, Unix permissions, отсутствие extra fields и фиксированный
алгоритм/уровень compression. Реализация обязана иметь byte-for-byte regression
test на одинаковом CF.

Таким образом, CF соответствует ровно тому состоянию конфигурации, на котором
основаны тестовые базы данного run.

## 10. Жизненный цикл server-профиля

`v8.prepare` восстанавливает и обновляет постоянную назначенную CI-базу
`sppr_ci_prepare`, после чего durable reservation сохраняет исключительное
владение этой Ref до cleanup.

На release-сегменте `v8.make.cf`:

1. проверяет reservation и точное соответствие `sppr_ci_prepare` текущему run;
2. запрещает новые сеансы и завершает оставшиеся сеансы штатным server adapter;
3. выгружает CF непосредственно из `sppr_ci_prepare`;
4. не создаёт `.dt`, не восстанавливает другую базу и не загружает исходники;
5. всегда снимает временный запрет сеансов, включая ошибку и отмену;
6. регистрирует `results/release.cf` и тот же детерминированный `release-archive`.

`v8.cleanup` не удаляет постоянные server Ref. Он завершает оставшиеся процессы и
сеансы текущего run, снимает session barrier, очищает dirty marker и освобождает
durable reservation. Базы `sppr_ci_yaxunit` и `sppr_ci_va` также остаются
зарегистрированными объектами кластера, но освобождаются для следующего run.

Release-путь не использует `prepared.dt`. Существующие внутренние механизмы
материализации отдельных test-баз не являются источником release CF.

## 11. Встроенный шаг `v8.cleanup`

Новая конфигурация schema v2:

```yaml
cleanup:
  enabled: true
  timeout: 10m
```

Для отладки:

```yaml
cleanup:
  enabled: false
  timeout: 10m
```

`v8.cleanup` является явным узлом полного plan. Planner требует его последним
встроенным шагом каждого pipeline, который содержит `v8.prepare`. После cleanup
нельзя размещать consumer prepared-базы, report, release или notification.

Run lifecycle изменяется на:

```text
running → awaiting-continuation → running → cleaning → terminal
                                      └──→ terminal-retained
terminal-retained --manual cleanup--> cleaning → terminal
```

Между сегментами run не terminal. `RunStore::finish` больше не удаляет базы сам:
после успешного `v8.cleanup` он только фиксирует cumulative exit и terminal state.
При `cleanup.enabled: false` lifecycle получает `terminal-retained`; такой run повторно
открывается только точной manual cleanup-командой. Cleanup идемпотентен, поэтому
reconciliation после crash не создаёт двойную очистку.

При `enabled: true` cleanup удаляет все зарегистрированные файловые database
payloads текущего run:

- staging prepare;
- `prepared/1Cv8.1CD`;
- файловые копии YAxUnit и Vanessa Automation;
- временные базы release/make, если они появились до миграции или при ошибке;
- `ibcmd-data`;
- будущие payload kinds только после добавления compile-time allowlist допустимой
  формы path и отдельных cleanup/reparse/crash tests. Одна запись в runtime
  registry не даёт права удалить новый вид ресурса.

Для server profile cleanup освобождает leases, session barriers и dirty markers,
но не удаляет назначенные server Ref.

При `enabled: false` узел завершается typed outcome `disabled`, записывает
`Cleanup: disabled by configuration`, сохраняет список удержанных ресурсов в
`run.json` и переводит lifecycle в terminal-retained. Это успешный исход cleanup,
но оператор явно отвечает за последующий `v8-ci cleanup --run-id`.

CI job `cleanup` получает handoff с `artifacts:when: always` и запускается после
промежуточных `allow_failure` jobs, если GitFlic не отменил весь pipeline. Cleanup
не изменяет исходную классификацию ошибки; собственная ошибка cleanup повышает итог
до infrastructure/exit `3` и сохраняет обе причины.

Cleanup job declares `needs` with `artifacts: false`: handoff не является условием
запуска cleanup. Если предыдущая job не успела выгрузить handoff, cleanup job
разрешено найти ровно
один незавершённый run по нормализованным project/pipeline/commit/runner identity в
durable index managed state. Ноль или несколько совпадений дают fail-closed ошибку;
поиск по ветке, «последнему run» или широкому каталогу запрещён. Полная отмена всего
pipeline может не запустить финальную cleanup job, поэтому следующий invocation и
ручная команда `v8-ci cleanup --run-id` выполняют ту же reconciliation-проверку.

## 12. Схема конфигурации интеграций

`v0.1.6` вводит schema `version: 2`, в которой структура соответствует identity
шага и отделяет operation от provider:

```yaml
version: 2

report:
  publish:
    allure:
      service_url: ${ALLURE_SERVICE_URL}
      project_id: ${ALLURE_PROJECT_ID}
      publish_mode: live
      request_timeout: 2m
      locks:
        mode: shared
        root: ${ALLURE_LOCK_ROOT}
        timeout: 2m

release:
  publish:
    gitflic:
      api_url: ${GITFLIC_API_URL}
      project: ${GITFLIC_PROJECT}
      token: ${GITFLIC_TOKEN}
      publish_mode: live
      connect_timeout: 10s
      request_timeout: 2m

notify:
  send:
    title: СППР CI
    locale: ru-RU
    timezone: Europe/Moscow
    telegram:
      api_url: https://api.telegram.org/
      chat_id: ${TELEGRAM_CHAT_ID}
      token: ${TELEGRAM_BOT_TOKEN}
      request_timeout: 3m
      publish_mode: live
```

Соответствие:

- `report.publish` выбирает один настроенный report provider; в `v0.1.6` это
  Allure;
- `release.publish` выбирает release provider; существующий GitFlic adapter
  становится вложенным provider, будущий GitLab сможет быть sibling adapter;
- `notify.send` выполняет настроенные notification providers; в `v0.1.6`
  реализован Telegram, будущие `email`/Mattermost добавляются без изменения шага.

В рамках миграции v0.1.6 продолжает читать schema `version: 1` без изменения её
старых полей. Parser сначала десериализует только discriminator `version`, затем
выбирает отдельный `RawConfigV1` или `RawConfigV2`, каждый с
`deny_unknown_fields`, и переводит результат во внутреннюю canonical model. Новые
`v8.cleanup`, continuation и вложенные integrations требуют `version: 2`.
Смешивание v1 и v2 полей отклоняется. Документация и СППР переходят на v2; удаление
v1 рассматривается только в отдельной будущей версии.

Совместимость v1 означает сохранение legacy semantics: старый pipeline, в котором
`v8.make.cf` запускается без `v8.prepare`, продолжает использовать прежний
empty-base/runner-build путь до отдельного удаления v1. Для schema v2 действует
строгий prepared-only контракт из раздела 4; v1 и v2 не смешиваются. Новая
сегментация, `release.publish` и `v8.cleanup` доступны только v2.

Config resolver остаётся lazy: секреты provider-а читаются только если выбранный
pipeline содержит соответствующий шаг и provider включён. Все provider results
отражаются в plan/run JSON без секретов.

## 13. Публикация report и release

`report.publish` получает только зарегистрированные результаты выбранных тестов
из handoff и не нуждается в checkout или prepared-базе. Allure project-lock,
публикация одного отчёта и экспорт точного emailable HTML сохраняют существующие
гарантии.

`v8.make.cf` формирует и регистрирует CF и `release-archive`. Следующий
`release.publish` использует только зарегистрированный archive и нормализованный CI
context. GitFlic provider работает через документированный HTTP API: создаёт либо
обновляет snapshot release/tag для точного commit, загружает ZIP, проверяет ответ и
применяет принятую retention-политику. Он не вызывает `git`, не читает `.git`, не
строит remote из checkout и не требует project files. Токен разрешается заново из
policy-approved environment только в release-сегменте.

Provider загружает ZIP под canonical display name зарегистрированного
`release-archive` и не переименовывает attachment. Поэтому snapshot ветки проекта
`sppr` получает файл `sppr-snapshot.cf.zip`, а release по тегу `v1.1.1.2` — файл
`sppr-v1_1_1_2.cf.zip`.

Для GitFlic используются `POST /project/{ownerAlias}/{projectAlias}/tag/create`,
`POST /project/{ownerAlias}/{projectAlias}/release`,
`POST /project/{ownerAlias}/{projectAlias}/release/{releaseUuid}/file` и
соответствующие `DELETE`-методы release API. Ответ проверяется по HTTP-коду и
identity (`tagName`, `commitId`, имя/размер/`hashSha256` attachment); 409 и timeout
сначала reconciled через GET списка/релиза, а не blindly повторяются. Тег с другим
commit отклоняется. В `v0.1.6` retention удаляет старые release objects и
attachments через API, но не обещает удаление Git-тегов: для этого нет используемого
публичного метода. Это ограничение и итоговый список сохранённых тегов проверяются
на live-приёмке.

Invocation context явно содержит `ref_kind: branch|tag`. Для `develop` создаётся
snapshot tag `snapshot-<shortsha>` и release с `preRelease: true`. Для pipeline,
запущенного на Git-теге, используется точное имя этого тега и обычный release
(`preRelease: false`, если политика проекта не задаёт иное). Reconcile сравнивает
пару tag/commit и не подменяет release другого запуска.

Для будущего GitLab добавляется sibling `release.publish.gitlab` с тем же входным
`release-archive`; он публикует attachment под тем же canonical display name, а
make, handoff и cleanup не меняются.

На `develop` job `release` выполняет continuation через `v8.make.cf` и
`release.publish`. `notify.send` запускается после неё, но по пользовательскому
требованию сообщает только имя и размер сформированного ZIP, без SHA-256 и release
URL. Отдельный pipeline `release` выполняет тот же publish перед cleanup.

## 14. Telegram-сообщение

Сообщение строится из нормализованного CI context и native run state, а не из
GitFlic-specific environment внутри Telegram adapter. Локальный запуск корректно
показывает отсутствующие CI-поля как `неизвестно` и не падает.

Правила значка:

- `✅` — тесты и инфраструктура успешны;
- `⚠️` — есть test failures, но отчёт и уведомление сформированы штатно;
- `❌` — infrastructure failure или cancellation, если уведомление ещё возможно.

Пример успешного `ci-develop`:

```text
✅ СППР CI #412
29.08.26 в 14:37

Инициатор: karataev-oa
Ветка: develop
Коммит: aed7619e2995
Источник: push

Этапы:
  Подготовка базы — успешно, 12 мин 41 сек
  YAxUnit — успешно: 140 из 144, пропущено 4, 2 мин 18 сек
  Vanessa Automation — успешно: 111 из 111, 3 мин 26 сек
  Allure report — опубликован
  Формирование CF — успешно, 5 мин 28 сек

CF: sppr-snapshot.cf.zip
Размер: 79,6 МБ

Общее время: 24 мин 11 сек
Результат: тестовая часть конвейера успешна
```

Пример штатного уведомления с упавшими тестами:

```text
⚠️ СППР CI #413
29.08.26 в 15:12

Инициатор: karataev-oa
Ветка: feature/example
Коммит: b61f5bc92731
Источник: push

Этапы:
  Подготовка базы — успешно, 12 мин 39 сек
  YAxUnit — ошибки: 138 из 144, ошибок 2, пропущено 4, 2 мин 21 сек
  Vanessa Automation — успешно: 111 из 111, 3 мин 24 сек
  Allure report — опубликован

Общее время: 18 мин 57 сек
Результат: тестовая часть конвейера содержит ошибки
```

При наличии HTML и diagnostics ZIP Telegram получает один media group. При одном
файле используется `sendDocument`, без файлов — `sendMessage`. Caption обрезается
только по Unicode-границам, причём обязательные строки результата и информация о
недоступном вложении сохраняются. Для `ci-develop` о CF выводятся только имя файла
и человекочитаемый размер. Имя берётся из display name зарегистрированного
`release-archive` и точно совпадает с именем attachment в Releases GitFlic/GitLab.
SHA-256 и подробный outcome остаются в `run.json` и логах.

Форматирование использует `notify.send.locale` и `notify.send.timezone`. Для
`ru-RU` дата имеет вид `dd.MM.yy в HH:mm`, длительность округляется до целых секунд
и раскладывается на часы/минуты/секунды, размер CF — bytes / 1 048 576 с одной
десятичной цифрой и подписью `МБ`, как в согласованном пользовательском шаблоне.

Публикации имеют разные гарантии после crash. Allure и GitFlic reconciled по
устойчивому provider identity (project, run, commit, release/tag, attachment hash),
поэтому повторный вызов не создаёт второй объект. Telegram гарантирует
at-least-once: durable intent позволяет повторить отправку, но при crash после
успешного HTTP-ответа возможен дубль. «Одно media group» является acceptance для
штатного (без crash) запуска; оператор видит duplicate-safe run id в диагностике.

## 15. Ошибки и exit codes

- `0` — выбранные сегменты успешны; намеренно disabled cleanup сам по себе не
  добавляет ошибку, но не стирает cumulative test/infra/cancel outcome;
- `1` — test failures; CI-адаптер разрешает следующим report/notify/cleanup jobs
  продолжить тот же run;
- `2` — config/plan/handoff contract error до внешнего изменения;
- `3` — infrastructure, потеря managed state, несовпадение identity/hash,
  publication failure или cleanup failure;
- `130` — отмена.

Handoff после test failure публикуется и принимается downstream. Handoff после
неоднозначной инфраструктурной ошибки запрещает `report.publish` и `v8.make.cf`, но
может использоваться `notify.send` в diagnostic-only режиме для отправки честного
инфраструктурного результата без ложного Allure/CF outcome. `v8.cleanup` остаётся
разрешён всегда, если identity однозначно проверена.

Native cumulative exit хранится независимо от process exit промежуточной CI job.
Только финальная cleanup job преобразует его в итоговый статус GitFlic; для СППР
единственное исключение — явно принятая адаптером карта test-only `1 → 0`.

## 16. Безопасность

- Managed state root задаётся только административной policy.
- Project config не может указать произвольный continuation path.
- Handoff использует относительные paths, no-follow checks, размер и SHA-256.
- Local RunStore, plan, canonical config snapshot и reservation защищаются теми же
  capability/no-follow правилами; перед каждым continuation повторно проверяется
  их generation и integrity metadata. Handoff не может заменить эти записи.
- File database locator никогда не переносится как доверенный внешний absolute
  path: continuation сопоставляет resource ID с локальным RunStore registry.
- Durable reservation связывается с project/pipeline/run/commit/runner identity.
- Trusted binary version и `runner_instance_id` поступают из административной
  runner-конфигурации, а не из project artifact.
- Server release работает только с назначенной `databases.prepare` выбранного
  profile и не принимает произвольную Ref из handoff.
- Секреты не входят в argv, handoff, `run.json`, diagnostics или Telegram.
- Cleanup удаляет только database payloads точного run через registry; рекурсивное
  удаление project root, state root или произвольного переданного пути запрещено.
- Внешние HTTP endpoints по-прежнему поддерживают HTTP и HTTPS с запретом
  credentials, fragment, query в base URL, redirect и смены configured origin.

## 17. Совместимость GitFlic и GitLab

CI-neutral границы:

1. v8-ci CLI получает нормализованный context явными аргументами/файлом.
2. Handoff — обычный versioned directory contract без вызовов API CI-системы.
3. Managed state и resource reservation принадлежат runner operations.
4. YAML конкретной системы отвечает только за checkout первой job, `needs`,
   artifact transport, промежуточный `allow_failure`, `artifacts:when: always`,
   runner selection и правила веток.
5. Report/release/notify providers не смешиваются с CI transport adapter.

Для GitLab позднее потребуется только `.gitlab-ci.yml`, который сопоставит GitLab
variables с context, поставит `GIT_STRATEGY: none` continuation jobs и передаст тот
же handoff. Если jobs могут выполняться на разных физических runners, GitLab
adapter должен либо закрепить один runner, либо явно завершить pipeline ошибкой:
передача prepared-базы через artifacts не становится fallback.

## 18. Миграция СППР

1. До переключения pipeline административно установить доверенный portable
   `v0.1.6` для Linux и Windows и сверить его с release checksum вне
   project/handoff; выпуск выполняется только после всех unit/e2e/live gates.
2. Перевести `v8ci.yaml` СППР на schema v2, nested providers, `cleanup` и четыре
   pipeline из раздела 4.
3. Добавить необходимые environment names, managed state roots и immutable
   `runner_instance_id` в host policy; значения секретов остаются во внешнем
   `sppr.env`.
4. Разделить оба `gitflic-ci_*.yaml` на реальные jobs и stages.
5. Для continuation jobs включить `GIT_STRATEGY: none`, `needs` и ограниченный
   handoff artifact.
6. Для `develop` выбирать `ci-develop`; для обычного Linux — `ci-linux`; Windows
   сохраняет `ci`; отдельный release использует `release`.
7. Перевести snapshot на checkout-free `release.publish.gitflic` и после live-
   приёмки удалить production-вызов legacy shell publisher.
8. После live-приёмки обновить всю документацию СППР и v8-ci; новые shell
   orchestrators не создавать.

## 19. Проверки и acceptance criteria

### 19.1 Config и planner

- schema v1 остаётся совместимой, schema v2 принимает nested providers и cleanup;
- смешанный v1/v2 config отклоняется;
- каждый schema v2 pipeline с prepare заканчивается `v8.cleanup`;
- schema v2: `v8.make.cf` без предыдущего `v8.prepare` отклоняется (legacy v1
  semantics проверяются отдельным regression-тестом);
- make после выбранных упавших тестов skipped и не публикует snapshot;
- полный plan JSON показывает cleanup, providers и segmentation checkpoints;
- disabled cleanup/provider явно виден в plan/result.

### 19.2 Continuation и handoff

- три и более процессов продолжают один run без повторного шага;
- изменённые pipeline/profile/commit/runner/config fingerprint отклоняются;
- tampered, foreign, oversized, symlink/reparse handoff отклоняется;
- handoff не содержит database payloads и секретов;
- test failure допускает report/notify/cleanup continuation;
- потеря local state не запускает prepare повторно.
- stale, replayed и два concurrent continuation одной generation отклоняются;
- trusted binary/version mismatch отклоняется до импорта state;
- повреждение local plan/run/reservation обнаруживается fail-closed;
- crash до/после atomic state write и до artifact upload остаётся recoverable.

### 19.3 File profile

- prepare создаёт одну prepared-базу;
- YAxUnit и VA используют отдельные копии;
- make.cf сохраняет CF из той же prepared-базы без runner build;
- до cleanup все базы остаются зарегистрированными;
- cleanup удаляет все database payloads и оставляет report/CF/diagnostics;
- cleanup disabled сохраняет базы и manual cleanup удаляет только выбранный run.

### 19.4 Server profile

- reservation не позволяет второму pipeline изменить `sppr_ci_prepare`;
- make.cf выгружает CF непосредственно из `sppr_ci_prepare` без `.dt`;
- session barrier снимается при success/error/cancel;
- crash-injection между deny/terminate/export/allow восстанавливается durable
  barrier intent;
- cleanup освобождает все leases/markers и не удаляет server Ref;
- cleanup disabled сохраняет reservation до manual cleanup.

### 19.5 GitFlic live

- обычный Linux pipeline показывает четыре стадии;
- develop показывает пять стадий в согласованном порядке;
- Windows не выполняет Telegram-запросов;
- continuation job log доказывает `GIT_STRATEGY: none` и отсутствие clone/fetch;
- release continuation не выполняет ни одной команды `git` и работает без `.git`;
- GitFlic artifact содержит только bounded handoff;
- второй runner с тем же tag отклоняется по `runner_instance_id`;
- один logical run создаёт один Allure report и одно Telegram media group;
- release CF и ZIP созданы из prepared-базы, API-only snapshot загружен, cleanup
  успешен;
- display name `release-archive`, имя attachment в Releases и имя в Telegram
  совпадают: для ветки используется `<project>-snapshot.cf.zip`, а тег `v1.1.1.2`
  даёт `<project>-v1_1_1_2.cf.zip` без изменения имени самого Git-тега;
- live failure-chain покрывает timeout/cancel producer job, отсутствие handoff,
  upload/download failure, malformed `needs` и missing workspace; cleanup всё равно
  находит exact run либо завершается fail-closed;
- snapshot на ветке получает `preRelease` и `snapshot-<shortsha>`, tag pipeline
  сохраняет точный tag/commit; retention удаляет release/attachments, а сохранённые
  Git-теги явно проверяются как известное ограничение API;
- test/infra failure доходит до cleanup; финальный GitFlic status соответствует
  cumulative outcome и принятой карте test-only `1 → 0`;
- Telegram соответствует шаблону, test failure использует `⚠️`, CF показывает
  только имя и размер.

### 19.6 Регрессии

- exit codes `0/1/2/3/130` сохраняют смысл;
- отмена гасит процессы и оставляет cleanup-recoverable state;
- полная отмена до cleanup восстанавливается manual/next-run reconciliation;
- v1 pipelines без segmented execution продолжают работать;
- local single-process run выполняет тот же полный pipeline без CI handoff;
- исходный seed, checkout и постоянные server Ref не удаляются cleanup.
- retained run очищается только точной manual cleanup-командой;
- Windows cleanup отклоняет symlink, junction и reparse chain.

## 20. Документация и релиз

В рамках реализации обновляются `README.md`, `docs/architecture.md`,
`docs/configuration.md`, `docs/operations.md`, `docs/security.md`,
`v8ci.example.yaml` и `CHANGELOG.md` по правилам проекта.

Эта спецификация разрешает разработку функциональности для целевой версии
`v0.1.6`, но сама по себе не разрешает изменение номера в Cargo, создание тега,
GitHub Release, публикацию assets, commit или push. Эти действия выполняются
только по отдельному прямому указанию владельца проекта.
