# Архитектура v8-ci

## 1. Назначение и границы

`v8-ci` — оркестратор CI для проектов 1С. Он читает декларативный YAML, строит
детерминированный план, запускает `v8-runner` локально или в Docker, управляет
временными информационными базами и сохраняет результаты каждого запуска.

Главные цели архитектуры:

- одинаковая модель `validate`, `plan` и `run` на рабочей станции и в CI;
- ранняя типизированная проверка конфигурации до внешних изменений;
- явное разделение ошибок конфигурации, тестов, инфраструктуры и отмены;
- воспроизводимый DAG и журнал переходов состояний;
- ограничение доступа конфигурации к окружению, файловой системе и сети политикой
  администратора хоста;
- безопасная отмена всего дерева процессов и централизованная финализация с очисткой;
- атомарная публикация локальных артефактов и восстановление после прерывания.

Не являются целями: замена `v8-runner`, универсальный workflow-язык, управление
секретами как отдельным vault, автоматическое доверие произвольным mount/URL и
неограниченный повтор операций с внешним побочным эффектом.

## 2. Модель доверия

Конфигурация проекта считается недоверенной. `HostPolicy`, переданная отдельным
файлом через CLI, представляет административное решение хоста и по умолчанию
запрещает всё (`deny_all`):

- `allowed_env` разрешает каждую переменную, используемую интерполяцией `${NAME}`;
- `mount_roots` ограничивает исходные каталоги Docker-mount;
- адрес публикации задаёт конфигурация интеграции; поддерживаются HTTP и HTTPS;
- `approved_shared_lock_roots` ограничивает корни межхостовых блокировок серверных
  баз.

Проект не может расширить файловые и environment-разрешения policy. Проверки
выполняются после разрешения относительных путей и до запуска процессов или сетевых
запросов. Для HTTP-клиента redirect, userinfo, fragment и уход запроса на другой
configured origin запрещены; исходный endpoint может использовать HTTP или HTTPS.

Секреты представлены `SecretString`, не раскрываются через `Debug`/`Display` и
собираются в `RedactionSet`. Редактирование применяется к диагностике, причинам
состояний и захваченному выводу процессов, включая обрезанный вывод на границе
секретной строки. Секрет всё же передаётся целевому процессу или HTTP-клиенту в
момент исполнения; поэтому доступ к каталогу запуска и памяти процесса остаётся
частью доверенной границы операционной системы.

## 3. Компоненты и направление зависимостей

```mermaid
flowchart TD
    CLI[cli + lib: composition root] --> CMP[composition]
    CLI --> CFG[config]
    CLI --> PLN[planner]
    CLI --> SCH[scheduler]
    CMP --> EXE[executor]
    CMP --> STEP[steps]
    CMP --> RUNNER[runner client]
    CMP --> IB[infobase providers]
    CMP --> INT[integrations]
    CMP --> STORE[run_store]
    SCH --> DOM[domain]
    PLN --> DOM
    EXE --> PROC[process port]
    STEP --> EXE
    STEP --> RUNNER
    STEP --> IB[infobase providers]
    STEP --> INT[integrations]
    RUNNER --> EXE
    IB --> STORE[run_store]
    INT --> STORE
    SCH --> STORE
    CFG --> DOM
```

Роли модулей:

- `cli` и `lib` — публичные команды, загрузка политики и верхнеуровневый lifecycle;
- `composition` — сборка runtime-сервисов и диспетчеризация узлов плана;
- `config` — сырые и разрешённые DTO, интерполяция, статическая и runtime-проверка;
- `domain` — идентификаторы шагов, DAG, зависимости, состояния и exit codes;
- `planner` — чистое преобразование pipeline в стабильный `Plan`;
- `scheduler` — единственный владелец переходов состояний, с параллельным и
  последовательным режимами исполнения;
- `process` — executor-независимый порт процесса и системная реализация;
- `executor` — локальная/Docker-среда, отображение путей и реализация `RuntimeProbe`;
- `runner` — эффективная конфигурация `v8-runner`, envelope и таблица совместимости;
- `steps` — реализации prepare/test/make/exec/publish поверх портов;
- `infobase` — файловый и серверный жизненный цикл баз;
- `run_store` — каталог запуска, lease, журнал, артефакты, очистка и reconciliation;
- `integrations` — Allure Docker Service, GitFlic и Telegram;
- `metrics` — безопасные метрики и диагностические агрегаты.

Внутреннее ядро не должно зависеть от CLI. Планировщик не выполняет I/O, scheduler
не знает о 1С, а провайдеры и шаги получают внешнее поведение через небольшие
объектно-безопасные порты. Это позволяет тестировать оркестрацию фейками без 1С,
Docker, сервера и сети.

## 4. Потоки `validate`, `plan` и `run`

Общая начальная часть команд:

1. YAML десериализуется с запретом неизвестных полей.
2. Выбирается профиль, выполняется разрешённая интерполяция, нормализуются пути,
   duration, URL, seed и короткая/расширенная форма шагов.
3. Получается неизменяемый `ResolvedConfig` вместе с `HostPolicy` и redaction set.
4. `validate_static` проверяет структуру и доверенные границы без сети и процессов.
5. Выбирается явно заданный pipeline либо существующий `default_pipeline`.

`plan` после этого вызывает только `Planner::build` и печатает стабильный JSON DAG.
Acceptance-тест проверяет отсутствие вызова runner: команда статична и не создаёт
внешних побочных эффектов.

`validate` создаёт выбранный executor и через его `RuntimeProbe` проверяет версию
runner, существование серверных ссылок и image-scoped путей. Проба принимает общий
`CancellationToken`; отмена имеет отдельную типизированную ошибку.
Для Docker writable validation root создаётся во временном каталоге и удаляется после команды;
project остаётся отдельным read-only mount. `ExecutorCommand.cwd` отображается в container path
и передаётся Docker как `--workdir`.

Целевой поток `run` выглядит так:

```mermaid
sequenceDiagram
    participant C as composition root
    participant S as RunStore
    participant P as Provider/steps
    participant Q as Scheduler
    participant E as Executor/process
    participant I as Integration/HTTP
    C->>S: create (с reconciliation старых run)
    C->>P: compose executor/provider/services
    C->>Q: run_serial(plan, StoreStepExecutor)
    Q->>S: write plan
    loop готовые узлы
        Q->>S: Pending → Ready → Running
        Q->>P: execute(store, node, cancellation)
        P->>E: runner/tool operation
        P->>I: publication operation
        E-->>P: typed outcome
        I-->>P: typed outcome
        P-->>Q: step outcome
        Q->>S: terminal state
    end
    C->>S: results, cleanup, finish(exit)
```

Публичный `run` создаёт `ExecutorContext`, выполняет runtime validation, строит план
и передаёт его вместе с `PipelineStepExecutor` в `Scheduler::run_serial`.
`PipelineStepExecutor` — stateful composition service: он хранит prepared и
materialized базы, номера попыток, тестовые артефакты и построенный `.cf`, а каждый
узел диспетчеризует в реальную реализацию шага:

- `v8.prepare` выбирает `FileInfobaseProvider` для file-профиля либо
  `ServerProvider` для server-профиля, затем запускает `PrepareStep`; build проходит
  через `RunnerClient`, migration — через runner/executor, `prepare.after` — через
  `ExecStep`;
- `v8.test.yaxunit` и `v8.test.va` материализуют назначенную базу и выполняются
  `TestStepExecutor`/`RunnerClient` с effective config и сохранением артефактов;
- произвольный `exec` проходит через confined `ExecStep`;
- `v8.make.cf` выбирает Designer builder для Designer sources и `ibcmd` для EDT,
  capability-relative выделяет file-базу в `steps/v8-make-cf/infobase`, инициализирует
  её через typed Designer operation, строит через неё effective config и сохраняет
  проверенный CF artifact;
- `report.publish`, `release.publish` и `notify.send` создают соответственно
  `AllurePublisher`, `GitFlicPublisher` и `TelegramNotifier` и вызывают
  `PublishStep` в разрешённом режиме.

Назначение file-базы для `v8.make.cf` принадлежит конкретному run root. `RunStore`
сначала проверяет всю цепочку на symlink/reparse, сохраняет ownership, затем через
закреплённую directory capability создаёт только managed directory. Затем
`SeedOperations::initialize_empty` создаёт `1Cv8.1CD` до runner push/make, а
`RunStore` с no-follow semantics проверяет, что результат — обычный файл внутри run
root. Путь проходит через обычный mapping contract executor и зарегистрирован для
terminal cleanup. Назначение не зависит от prepared lease,
поэтому planner и composition одинаково поддерживают отдельный release pipeline
`v8.make.cf → release.publish` без `v8.prepare`.

File provider получает scope `Local` или `Docker` из выбранного executor. Empty seed
инициализируется Designer adapter в выбранном executor, host dump восстанавливается им же,
а image-scoped `.1CD` копируется внутри Docker-команды. Server provider собирается с
назначениями баз, lock policy, owner metadata и runtime-операциями `rac`/Designer.
Runtime validation использует тот же executor для версии runner и image path, а для
server ref — production-адаптер `rac`. Успешный exit принимается только вместе с одним
однозначным типизированным JSON-ответом, содержащим `reference` и `protected`;
пустой, повреждённый или неоднозначный stdout становится typed runtime failure.
E2E-тесты публичного CLI покрывают local file,
Docker image seed, server operations, runner diagnostics, exec/CF и все три dry-run
publication adapters через fake process binaries и локальные HTTP-конструкции; это не
live-проверка Docker daemon, 1С, кластера или внешних сервисов.

## Staged continuation

Schema v2 может выполнить один статический DAG несколькими процессами. Первый `run --through`
создаёт authoritative managed state и durable reservation; `continue` принимает одноразовое
поколение handoff и исполняет только ещё не завершённый prefix. Handoff переносит bounded
метаданные и разрешённые результаты, но не checkout, базу или секреты. Полный локальный `run`
использует тот же DAG и шаги без handoff.

Все сегменты обязаны попасть на один физический runner с тем же `runner_instance_id` и
administrative managed-state root. Native cumulative outcome хранится отдельно от exit code
промежуточной job. Комплект CFE и SHA-256 хранится в `results/cfe/` управляемого запуска.
Перед публикацией проверяются зарегистрированный манифест, имена расширений, контрольные
суммы и состояние сборщиков. Test failure допускает report/notify/cleanup, но блокирует make/release;
infra/cancel допускает только diagnostic notify и cleanup.

## 5. Конфигурация и `HostPolicy`

Разделение `RawConfig`/`ResolvedConfig` не позволяет остальным слоям работать с
непроверенными строками. Разрешённая модель содержит исчерпывающие enum для
executor (`Local`/`Docker`), базы (`File`/`Server`), seed, DBMS, lock mode,
типов шагов и publication mode. Короткие шаги и расширенные шаги с timeout/retry
приводятся к одному `StepSpec`.

Статическая проверка, среди прочего, отклоняет:

- отсутствующие или административно неразрешённые переменные окружения;
- частичную/неверную интерполяцию и literal secrets там, где требуется env;
- неизвестные profile/pipeline/step, неверные timeout и retry;
- пересекающиеся Docker targets, mount вне разрешённого корня и локальный доступ к
  image-scoped seed;
- endpoint с неподдерживаемой схемой, credentials или fragment;
- shared lock root вне административно утверждённого набора.

`PublishMode` по умолчанию равен `Disabled`. `DryRun` формирует локальное evidence,
не обращаясь к сервису. `Live` выполняется при `publish_mode = live`.

Интерполяция `${NAME}` и каждое имя из `executor.env` без
`HostPolicy.allowed_env` отклоняются typed `EnvNotAllowed`. Resolver сначала проверяет
весь запрошенный список и только затем читает разрешённые значения, поэтому ошибочная
конфигурация не вызывает даже частичного чтения environment.

`RuntimeProbe` — единственная граница динамической валидации конфигурации. Поэтому
`validate_static` доказуемо не пользуется процессами, Docker, сервером или сетью, а
runtime-проверку можно заменить executor-независимым фейком.

## 6. План и scheduler

`Planner` присваивает узлам стабильные ordinal и identity. Встроенный шаг нельзя
дублировать; retry разрешён только тестам. Зависимости описывают не просто порядок,
а ожидаемое условие:

- `Artifact` требует успешного producer (`prepare` для тестов, `make.cf` для release);
- `AllSelectedTestsTerminal` запускает report после любого терминального исхода всех
  выбранных тестов;
- `PipelineTerminal` запускает notification после терминализации всех предыдущих
  узлов.

Последние два вида образуют terminal fan-in: отчёт и уведомление не исчезают только
из-за упавшего теста. В то же время потребитель артефакта получает `Skipped` с
типизированной причиной, если producer не завершился успешно. `Plan::try_new`
проверяет identity, ссылки, циклы и полноту fan-in.

Scheduler владеет автоматом:

`Pending → Ready → Running → Succeeded | TestFailed | InfraFailed | Cancelled | Skipped`.

Каждый переход сначала проверяется и сохраняется `RunStore`. Готовые узлы выбираются
детерминированно по ordinal и identity. Универсальный `Scheduler::run` принимает
потокобезопасный `StepExecutor`, соблюдает `max_parallel`, выдаёт каждой активной
задаче дочерний token, а при отмене гасит и дожидается весь активный набор. Этот API
остаётся доступным для независимых, не владеющих общим mutable state исполнителей.

Публичный CLI использует `Scheduler::run_serial` и `StoreStepExecutor`. Такой
executor получает `&mut RunStore` и сам является изменяемым: prepare должен передать
prepared lease тестам, тесты накапливают attempts/materialized bases и report
artifacts, а make передаёт CF в release. Последовательный запуск делает ownership и
порядок атомарной регистрации этих ресурсов однозначными без внутреннего mutex или
копирования state. Это осознанный composition boundary, а не ограничение DAG:
readiness, dependency semantics, terminal fan-in, start order и классификация исхода
в обоих режимах общие.

Retry теста происходит только после `quiesce_before_retry`, то есть после
подтверждения, что предыдущая попытка перестала владеть процессами/ресурсами. В
параллельном режиме scheduler отменяет дочерние токены и дожидается активных задач;
в serial mode текущий вызов получает cancellation, после его возврата оставшиеся
нетерминальные узлы одним сохранением переходят в `Cancelled`.

Итоговая классификация имеет приоритет: отмена — `130`, инфраструктура — `3`,
ошибка конфигурации — `2`, тесты — `1`, успех — `0`. `Skipped` сам по себе не
маскирует первичную причину.

## 7. Executor, процессы и отмена

`ExecutorContext` скрывает различия local/Docker, формирует стабильный layout
проекта и run root, фильтрует environment через policy и отображает пути в
`/workspace` и `/v8-ci-run`. Docker-команды получают контролируемые mounts и
уникальную execution identity.

`ProcessPort` принимает executable, args, cwd, environment, timeout,
`ProcessSensitivity` и cancellation. `SystemProcessPort`:

- проверяет executable и cwd до spawn;
- очищает/формирует окружение на границе запуска;
- ограниченно читает stdout/stderr и редактирует секреты;
- различает exit, timeout, cancellation и неподтверждённое завершение дерева;
- хранит ownership дочернего процесса до подтверждённого завершения.

На Unix процесс запускается в отдельной process group и завершается как группа. На
Windows используется Job Object; закрытие/terminate должно охватить потомков.
Timeout и внешний сигнал проходят тем же путём отмены. `Drop` владельца остаётся
страховкой, но нормальный контракт требует дождаться shutdown; новый retry нельзя
начать до quiescence.

`main` преобразует Ctrl-C, Unix SIGTERM и Windows Ctrl-Break в общий
`CancellationToken`. Это не расширяет доверие и не отменяет финализацию уже созданного
run: acceptance-тесты проверяют terminal exit после сигнала.

## 8. Контракт `v8-runner`

`RunnerClient` строит команду, запускает её через executor и всегда сохраняет
диагностику шага: JSON envelope, stdout, stderr и классифицированный result. Матрица
`runner::compat` сопоставляет команду (`version`, `launch`, `build`, `make`, `test`),
process status и версионированный envelope. Неизвестные enum/схема, отсутствие
обязательного wait/result и противоречие JSON с exit status считаются неподдержанным
контрактом, а не успешным запуском.

После executor preflight проверенная `RunnerIdentity` сразу записывается в `run.json`:
для local это канонический абсолютный путь и версия, для Docker — pinned image ID и
версия. Та же identity, redacted command identifier и argv входят в `result.json` каждого
runner-вызова, включая spawn error, timeout и cancellation. Host executable,
заданный именем, сначала разрешается через `PATH`; process port получает только
канонический абсолютный путь. Команды внутри Docker остаются путями пространства image.

`EffectiveConfigBuilder` объединяет базовый `v8project.yaml`, локальный overlay и
назначенную информационную базу, затем отображает пути для executor. Файл создаётся
в приватном каталоге запуска, на Windows получает ограниченный ACL и удаляется
RAII-guard после команды. Исходные project-файлы не переписываются. Диагностика
публикуется даже при ошибке процесса или отмене; секреты проходят через общий набор
редакции.

## 9. Провайдеры информационных баз

Общий `InfobaseProvider` задаёт три стадии:

1. `stage` создаёт из seed изолированную рабочую базу;
2. `publish_prepared` атомарно фиксирует подготовленный snapshot;
3. `materialize_for_test` создаёт независимого consumer для тестового шага.

`ResourceLease` переносится вместе с `StagedInfobase`/`PreparedInfobase` и удерживает
как зарегистрированные payload, так и внешний ресурс. Потеря значения не должна
оставлять lock: освобождение реализовано через RAII.

Файловый провайдер никогда не изменяет seed. Writable staging и test-копии он выделяет
через тот же capability-backed `RunStore` API до первой записи. Host-scoped `.1CD`/`.dt`
копируется или восстанавливается в `staging`, затем публикуется в `prepared`; каждому
тесту выдаётся своя копия в `steps/<identity>/infobase`. Image-scoped seed допустим
только в Docker. Все пути должны оставаться в управляемом run root.

Серверный провайдер использует три явно назначенные базы: подготовительную,
YAxUnit и Vanessa Automation. Ключ блокировки — хеш нормализованных endpoint и ref;
рядом атомарно пишется owner metadata. В local mode lock хранится в
`diagnostics/server-locks` и координирует только процессы данного хоста. Shared mode
разрешён лишь для утверждённого корня, после административного attest и проверки
реальной exclusive-lock semantics файловой системы.

Connection endpoint и administration endpoint разделены без дублирования host. Поле
`server` содержит host и optional порт кластера 1С (default 1541), `ras_port` — только
порт RAS (default 1545). Runtime получает единственный подходящий cluster UUID через
native `rac cluster list`, строит case-insensitive map `Ref -> infobase UUID` из
`rac infobase summary list` и кэширует каталог на время provider. Session barrier
использует `rac infobase update --sessions-deny=on|off`, `rac session list` и
`rac session terminate`; при запрете создаётся run-private permission code, тот же код передаётся
Designer через `/UC`. Отсутствие или неоднозначность UUID является typed infra failure.

Application credentials server-профиля принадлежат connection contract целиком. Они
попадают в приватные effective-конфигурации `v8-runner` и в прямые Designer-вызовы.
`/DumpIB` всегда получает `/N`, а `/P` — только для непустого пароля. `/RestoreIB` сначала
использует credentials, затем
один раз повторяется без них для только что созданной базы без пользователей; cluster
credentials используются только RAC.
Оба вида секретов регистрируются в `RedactionSet` до запуска процесса.

Server assignment заменяет в effective-конфигурации весь DBMS connection contract, а не только
имя базы: `kind`, `server`, `name`, `user`, `password`. Для Vanessa любой профиль создаёт
private-копию VAParams и фиксирует оба Allure output в
`private/build/out/allure/bdd` текущей попытки. Server-профиль дополнительно передаёт
`/UseHwLicenses-` TestManager и дочерним TestClient. Проектный VAParams остаётся read-only.
После runner обычные top-level Allure files проходят journalled-публикацию RunStore, попадают
в `run.json` и список `report.publish`; успешная публикация удаляет весь private output.

Перед restore создаётся `.dirty` marker. Он снимается только после успешной операции
и обязательного барьера восстановления сессий. Ошибка, stale activity или отмена
оставляет marker как доказательство незавершённого состояния; следующий успешный
restore восстанавливает базу и очищает marker. Порядок владения: lock → запрет новых
сессий → завершение/restore или dump → разрешение сессий → unlock. Cleanup обязан
попытаться вернуть сессии даже при первичной ошибке. Если одновременно провалились
основная операция и `allow_sessions`, barrier возвращает typed combined error с обеими
уже редактированными причинами; ошибка снятия запрета сессий не теряется.

## 10. Каталог запуска, артефакты и восстановление

Каждый запуск имеет уникальный каталог `build/v8-ci/<uuid>` и межпроцессный lease.
Основная форма:

```text
build/v8-ci/<run-id>/
├── run.json
├── plan.json
├── staging/
├── scratch/              # краткоживущие outputs внешнего runner
├── prepared/
├── steps/<step-id>/
├── results/
└── diagnostics/
```

`run.json` — версионируемый источник истины о lifecycle, состояниях, payload,
артефактах, незавершённой публикации и cleanup. Он и `plan.json` записываются через
временный файл, flush/sync и atomic replace. Операции используют capability directory,
запрещают path traversal, symlink/reparse chain и публикацию из любого места, кроме
`staging`. Для артефакта до replace вычисляются размер и SHA-256.

Публикация — мини-транзакция: сохранить intent → атомарно заменить destination →
сохранить metadata и снять intent. При следующем `create` reconciliation захватывает
lease только неактивных run, сравнивает staged/destination с ожидаемым hash и либо
завершает публикацию, либо фиксирует неоднозначную инфраструктурную ошибку. На
Windows transient rename errors имеют ограниченный retry; fallback для неподдержанной
операции сохраняет исходную семантику.

Typed результат создаётся для каждого publication adapter, включая `Disabled`, когда
его конфигурация отсутствует. Dry-run adapter возвращает immutable evidence DTO и не
получает final path. Composition записывает bytes только в private `staging`, затем
публикует тем же journalled `RunStore` protocol; result и evidence имеют SHA-256,
поэтому crash до intent не оставляет final-файл, а symlink/reparse destination отклоняется.
Перед staging evidence проходит общий `RedactionSet`; hash вычисляется уже по очищенным
bytes, поэтому секрет не появляется ни в final artifact, ни в artifact journal.
Для live Allure composition сначала регистрирует bounded emailable HTML по фиксированному
пути `results/publications/report.publish/report.html`, а уже затем сериализует
`result.json` с этим путём. Сырые HTML-байты в JSON не входят. Если export недоступен,
результат остаётся `Published` с ограниченной typed-причиной `unavailable`, HTML-файл и
artifact entry не создаются. Ошибка регистрации заявленного HTML остаётся fail-closed.

Infrastructure outcome может нести typed `FailureReason`. Для non-runner ошибок
provider, effective config, artifact validation/publication и retry quiescence причина
проходит через `TestResult`/`StepExecutionOutcome`, редактируется и сохраняется в audit.
Тот же typed transport применяется к prepare, exec, make-CF и required publication.

YAxUnit сначала экспортирует JUnit в уникальный `scratch/test-junit/<uuid>`. На Windows
RunnerClient ждёт видимость Docker bind-mount файла ограниченное время, сохраняет его bytes до
атомарной публикации runner diagnostics, затем test-step копирует bytes в разрешённый `staging`,
публикует JUnit через RunStore и удаляет scratch. Поэтому внешний runner не пишет напрямую в
journalled `steps/`, а диагностическая публикация не может потерять ещё не зарегистрированный XML.

Vanessa пишет Allure не в рабочее дерево проекта, а в фиксированный private-каталог попытки.
Произвольный caller path не принимается. До копирования весь top-level проверяется как набор
обычных файлов без symlink/reparse и вложенных каталогов; пустой или отсутствующий output даёт
typed `test.artifact`. Только после полной проверки файлы публикуются через staging/RunStore.

Payload базы регистрируется вместе с допустимой формой пути. `finish` сначала
фиксирует `Terminalizing`, затем удаляет зарегистрированные базы и только после этого
записывает `Terminal`. Ошибка cleanup повышает итог до infrastructure. Флаг
`keep_failed_infobase` сохраняет базу только для неуспешного запуска и явно отражается
в state. Reconciliation продолжает прерванную очистку, не трогая активный lease.

Верхнеуровневый `run_pipeline` после `RunStore::create` собирает все последующие
результаты в единый terminalization path. Ошибки подготовки executor, runtime
validation, planner/composition, scheduler и записи summary классифицируются своим
`AppExitCode`, после чего `finish` обязательно выполняет cleanup с учётом
`keep_failed_infobase`. Первичная ошибка сохраняется; ошибка finalization или повышение
exit из-за cleanup классифицируется как infrastructure.

## 11. Интеграции и идемпотентность

Интеграции реализованы за портами `ReportPublisher`, `ReleasePublisher` и `Notifier`:

- Allure собирает только безопасные уникальные файлы результатов, сериализует публикацию
  project-lock-ом и до освобождения lock экспортирует соответствующий emailable HTML;
- GitFlic проверяет путь, размер и SHA-256 `.cf`, создаёт/reconciles release и upload;
- Telegram отправляет best-effort уведомление и ограниченный архив диагностики.
- Scheduler до выполнения регистрирует в `run.json` корневой `.log` для каждого узла
  плана. Явный `StageLogHandle` проходит до subprocess boundary; полный stdout/stderr
  записывается до формирования ограниченного in-memory tail. Завершение лога и
  terminal state связаны восстанавливаемым pending-состоянием, поэтому crash не
  приводит к повторному запуску уже завершённого шага.
- Импорт файловых логов использует отдельный pending-checkpoint в `run.json` с
  позицией корневого лога и концом исходного snapshot. После crash незавершённый
  append откатывается к сохранённой позиции. В человекочитаемый лог пишутся только
  путь, операция, размер и часовой пояс источника; технические identity, диапазоны
  и SHA-256 остаются внутренним состоянием.
- Telegram собирает только зарегистрированные завершённые логи до `notify.send`.
  ZIP имеет плоскую структуру, не включает `run.json`, базы и каталоги шагов;
  лимит одной независимо читаемой части — 45 MiB. `notify_send.log` и
  `v8_cleanup.log` сохраняются в state, но не могут войти в собственное уведомление.
  Вложений в одном media group не больше 10; файлы читаются в multipart потоково.
  Manifest, отправляемый batch и число подтверждённых batch сохраняются до сетевого
  вызова и после ответа, поэтому неоднозначно отправленный batch автоматически не
  дублируется.

У всех запросов есть cancellation и абсолютный deadline; HTTP body ограничен,
redirect запрещён, сетевые ошибки не раскрывают чувствительные детали. `Disabled`
не делает I/O, `DryRun` сохраняет редактированное evidence, `Live` выполняет запрос.
Общий предел ответов интеграций равен 8 МиБ; emailable export использует отдельный
потоковый предел 10 МиБ, не расширяя лимиты остальных API.

Идемпотентность задаётся бизнес-ключом и локальным evidence, а не слепым retry.
Неоднозначный upload GitFlic не повторяется в той же попытке: следующий вызов сначала
сверяет удалённое состояние. Уведомление Telegram — типизированный best-effort
исход (`Sent`, `Rejected`, `Oversized`, `Cancelled`, `Deadline`), поэтому его отказ
не должен менять уже установленный результат тестов.

Composition root создаёт реальные adapters только при достижении соответствующего
узла. Report передаёт Allure список зарегистрированных тестовых артефактов. Release
требует ранее построенный CF и непустой tag из `V8_CI_RELEASE_TAG` или
`CI_COMMIT_TAG`; отсутствие любого из них — infrastructure outcome. Notification
формирует итог запуска и остаётся best-effort. В `DryRun` каждый adapter пишет своё
evidence (`allure-dry-run.json`, `gitflic-dry-run.json`,
`telegram-dry-run.json`) без HTTP; E2E публичного CLI проверяет этот dispatch.

## 12. Инварианты и расширение

Критические инварианты:

- после `resolve_config` нет неразобранных пользовательских строк в runtime-модели;
- static validate не запускает процессы и не использует сеть;
- один step identity соответствует одному узлу и одному каталогу диагностики;
- только scheduler переводит шаги между разрешёнными состояниями;
- terminal fan-in ждёт терминальности, artifact edge — успеха producer;
- retry начинается только после подтверждённого освобождения предыдущей попытки;
- исходный seed и project config неизменяемы;
- базы и артефакты создаются только внутри управляемого run root;
- публикация наружу выключена по умолчанию и требует двух административных допусков;
- любой открытый внешний ресурс представлен lease/guard с явным lifecycle;
- cleanup и reconciliation не скрывают неоднозначность инфраструктуры.

Новый executor добавляется реализацией общего контекста запуска и `RuntimeProbe`,
не изменяя planner/scheduler. Новый тип базы реализует `InfobaseProvider`; новая
публикация — один из integration ports. Новый встроенный шаг требует расширить
исчерпывающие `StepKind`, payload, семантику зависимостей и compatibility-тесты. Для
произвольной команды уже существует `ExecSpec`, но она всё равно проходит policy,
redaction, timeout и process ownership.

## 13. Переносимость и известные пробелы проверки

Поддерживаются Windows и Unix, однако механизмы ownership различаются: Job Object
против process group, named mutex против advisory file lock, Windows ACL/reparse и
atomic replace против Unix permissions/symlink. Shared server lock зависит не от
названия файловой системы, а от проверенной семантики exclusive lock; на экзотических
FS оператор обязан подтвердить её отдельно. Docker требует корректного отображения
host/image путей и доступного CLI/daemon.

Обычный test suite использует фейки процессов, runner, server operations и локальные
HTTP-серверы. Он проверяет контракты и отсутствие внешних мутаций, но не доказывает
совместимость с конкретной установленной 1С, реальным кластером, Docker daemon,
Allure, GitFlic или Telegram.

Opt-in harness с feature `live-1c` теперь запускает скомпилированный публичный CLI,
а не только проверяет входные hash. Четыре переменные `V8_CI_ACCEPTANCE_*` имеют
all-or-none семантику: без всех переменных тесты пропускаются, частичная настройка
является ошибкой. Для EDT harness дважды запускает Docker file-профиль с одним seed,
YAxUnit и VA и требует два разных run ID. Для Designer исходный проект сначала
копируется во временный contour, после чего выполняется только compatibility prepare. Disposable
`src` монтируется отдельным rw mount, потому что Designer обновляет `ConfigDumpInfo.xml`; оригинал
и остальная копия остаются read-only.
Оба сценария сравнивают SHA-256 seed и tree hash исходников, используют отдельный
read-only file mount для seed, проверяют опубликованное безопасное evidence фактических
connections (`Admin`, без password), отсутствие `1Cv8.1CD`, `.dt` и `ibcmd-data` во
всех run roots и отсутствие оставшихся Docker containers с label соответствующих run
ID. Run ID harness получает из JSON stdout публичной команды `run`, а не выводит из
содержимого build-каталога.

2026-08-24 opt-in harness успешно выполнил два EDT run и Designer prepare против локально
проверенного image с OpenJDK 17, Xvfb и сетевой HASP-лицензией. 2026-08-26 реальный server
acceptance прошёл с кластером, PostgreSQL и local locks. Непроверенными внешними воротами остаются
shared lock FS, `Live`-публикации в Allure/GitFlic/Telegram и отдельно авторизуемое переключение
entrypoints проекта `otus_JenkinsExample_EDT`. Обычные E2E с фейками доказывают composition и
dispatch, но не заменяют эти внешние проверки.

## Syntax и граф выполнения

Pipeline с `needs` сохраняет V2 executable plan с режимом Graph и общим max_parallel. Scoped workers используют существующий executor и общий RunStore через короткие синхронные операции; независимые проверки занимают слоты, включая отдельные группы VA. Подготовка, публикация и очистка исполняются с соблюдением предметных барьеров. Неизвестное состояние дочернего процесса или серверной базы блокирует новых потребителей до безопасного восстановления.

Syntax материализует свою базу из PreparedInfobase. Адаптер создаёт минимальную конфигурацию Designer для существующего runner, дополняет JSON диагностиками из журнала, применяет буквальные исключения и пишет JUnit отдельно от технических артефактов. Report выбирает последнюю завершённую попытку каждого набора, включая syntax и каждую VA-группу, и делает одну общую публикацию.

Для продолжения syntax не нужны исходники EDT: канонический snapshot содержит только настройки поиска платформы из слоёв runner и зафиксированные исключения. Приватный файл исключений проверяется по размеру и SHA snapshot при handoff и не регистрируется как публичный тестовый артефакт. GUI строит граф по структурированным зависимостям executable plan; порядок YAML не используется как замена edges.
