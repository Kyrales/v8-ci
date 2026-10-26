# SonarQube Implementation Plan

Статус: план реализации и приёмки; повторное независимое ревью 2026-10-26.
Проверка плана не подтверждает готовность текущего кода или работающего deployment.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Развернуть SonarQube на dockerman и отправлять анализ 1С из отдельного контейнера через этап v8-ci со ссылкой в CLI, GUI и GitLab.

**Architecture:** SonarQube/PostgreSQL — постоянный Compose deployment, scanner — отдельный контейнер на попытку. Scanner монтирует доступный checkout либо получает snapshot через Docker API, имеет отдельный writable workspace и постоянный кеш. Результат отправки сохраняется независимо от контейнера и переносится через handoff.

**Tech Stack:** Rust 1.98/edition 2024, Tokio/ProcessPort, Docker CLI/OpenSSH, WPF/.NET, GitLab CI annotations/dotenv, SonarScanner CLI, SonarQube Community + branch/BSL plugins, PostgreSQL 16.

**Spec:** `docs/superpowers/specs/2026-10-26-sonarqube-design.md` (исходный commit feb7d94).

## Global Constraints

- Identity этапа: `sonar.scan`; исходники не требуют подготовленной ИБ.
- `sonar-project.properties` — источник проектных настроек; YAML/GUI не дублируют key/name/version/sources/exclusions/BSL.
- `sonar.qualitygate.wait=false`; успех — «Отчёт отправлен, обработка в SonarQube», ошибки отправки не подавлять.
- Mount при доступном daemon каталоге, transfer иначе; Windows сама по себе не требует transfer.
- Docker endpoint/image scanner отделены от образа 1С; никаких вложенных Docker-вызовов внутри 1С-контейнера.
- SONAR_TOKEN только через разрешённое секретное окружение; не сохранять token в argv, snapshot, handoff или логах.
- Новый сервер: dockerman / 192.168.1.59, `/srv/sonarqube`, LAN `http://192.168.1.59:9000`; БД без опубликованного порта.
- Server image: `mc1arke/sonarqube-with-community-branch-plugin:26.2.0.119303-community@sha256:b26feb162b673c09d38ebca16e71121b4fd9b2660ce16c8baca0e9085466445e`.
- Существующий branch plugin сохраняется в named extensions volume; БД/data/logs/extensions не удалять.
- Серверные мутации — только после discovery и согласования точных команд по docker skill; не считать этот план разрешением на них.
- GitLab scanner запускается в checkout job до handoff; report/notify continuation используют сохранённый результат без повторного анализа.
- Работать в текущей `feature/12_sonarqube`, новый worktree не создавать. Push/pipeline — отдельная авторизация.
- После изменений приложения обязателен стандартный `./build-release.ps1` без OutputDirectory; не останавливать GUI при блокировке EXE.

## Review Focus

1. Linux runner в контейнере: host path checkout может отличаться — проверять соответствие файлов перед scanner, тест Task 4.
2. Properties с пробелами, escapes, переносами и внешним coverage внутри build: сохранить точные настройки/явные входы, тест Task 3.
3. Отмена после создания контейнера, но до получения его ID: найти только свои ресурсы по ownership, тест Task 4.
4. Scanner exit 0 со старыми/неполными metadata: не публиковать ложную ссылку, тест Task 5.
5. Неполный MR context и tag pipeline: не смешивать branch и PR overrides, тест Task 2.

## Карта изменений и порядок поставки

План объединяет три поставки в рамках одного сценария: A — воспроизводимый сервер
(Tasks 1, 9), B — проверяемый scanner stage (Tasks 2–7), C — GitLab и готовый релиз
(Tasks 8, 10). A и B можно проверять отдельно; Task 9 требует готового scanner для
финальной пробы. Код сервера не смешивать с кодом приложения.

Новые Rust-модули: `src/steps/sonar/{mod,context,inputs,metadata,gitlab}.rs`,
`src/executor/sonar.rs`. Последний управляет Docker, не v8-runner.
Интеграционные точки: config/{model,structure,validate,snapshot}, planner,
composition/graph, scheduler при необходимости, run_store, continuation/handoff,
lib (CLI), gui inspect/preflight/protocol.
GUI: ConfigurationForm/Document, StageSelection, RunReader, ResultSummary,
новый SonarPublicationReader, RunViewModel.Observation, HistoryIndex.
Fixtures/tests создаются рядом с соответствующими существующими наборами.
Server assets: `examples/sonarqube/{compose.yaml,.env.example,README.md,versions.json}`.
Внешний пример: `F:/1C/Projects/v8_ci_gitlab/{v8ci.yaml,.gitlab-ci.yml,sonar-project.properties,README.md}`.

### Task 1: Зафиксировать совместимый deployment и scanner image

**Files:** Create `examples/sonarqube/compose.yaml`, `.env.example`, `README.md`, `versions.json`.
**Interfaces:** Produces `versions.json` с exact image refs/digests, BSL JAR URL/SHA256, UID/GID scanner и проверенными platform requirements; Compose потребляет эти выбранные версии, env example содержит только placeholders.

- [ ] Сверить официальный scanner image, BSL release и матрицу с закреплённым SonarQube; выбрать опубликованный stable scanner tag, digest и совместимый BSL JAR, записать полученные значения в versions.json со ссылками на источники. Не использовать latest; при отсутствии подтверждённой совместимости остановить выбор и сообщить факт.
- [ ] Подготовить Compose по локальному примеру: named volumes, PostgreSQL 16 с закреплённым digest, healthcheck БД, API healthcheck SonarQube доступным в образе инструментом, restart unless-stopped, bind `192.168.1.59:9000:9000`, БД без ports. Записать requirements ОС, ресурсные лимиты, порядок установки JAR и rollback с сохранением томов.
- [ ] Проверить локальный `docker compose --env-file <temporary-placeholder-env> -f examples/sonarqube/compose.yaml config --quiet`; exit 0. Не запускать deployment и не читать .env существующего SonarQube. Проверить отсутствие настоящих credentials в diff.
- [ ] Commit: `docs: add pinned SonarQube deployment recipe` (только эти четыре файла).

### Task 2: Контракт config, stage identity и branch context

**Files:** Modify `src/config/{model,structure,validate,snapshot,mod}.rs`, `src/domain/step.rs` при необходимости, `src/steps/mod.rs`; Create `src/steps/sonar/{mod,context}.rs`; Test `tests/config.rs`, новый `tests/sonar_steps.rs`.
**Interfaces:** `SonarConfig { properties_file: PathBuf, server_url: Url, token_env: String, scanner: SonarScannerConfig }`; `SonarScannerConfig { image: String, context: Option<String>, transport: SonarTransport, host_project_root: Option<String>, timeout: Duration, cache_volume: Option<String> }`; `SonarTransport::{Auto,Mount,Copy}`. `SonarContext::{Main,Branch(String),PullRequest { key, branch, base }}`; `resolve_sonar_context(ci: Option<&CiContext>, env: &dyn EnvSource) -> Result<SonarContext, SonarError>`.

Daemon-side `host_project_root` — строка абсолютного Linux path, не клиентский PathBuf. `HostPolicy` получает необязательный `sonar_mounts: Vec<SonarMountGrant>` с `SonarMountGrant { endpoint: String, root: String }`; пустой список запрещает explicit foreign-namespace mapping. Для same-namespace local mount действует existing mount_roots. Обновить load/snapshot и GUI PolicyBuilder/PolicyWorkspace без изменения defaults существующих проектов.

- [ ] Добавить failing config/context тесты с assertions: `identity=="sonar.scan"`; properties default `sonar-project.properties`; transport default auto; timeout default 10m; token_env default SONAR_TOKEN; отсутствие Sonar секции не меняет старый проект; stage без Sonar секции отклонён; запрещённый policy env отклонён; snapshot содержит secret reference, а не значение. MR с key/branch/base даёт только PR args; неполный MR — ошибка; tag даёт Main; обычная ветка — Branch.
- [ ] Run `cargo test --test config sonar` и `cargo test --test sonar_steps context`; ожидается FAIL на отсутствующем контракте.
- [ ] Реализовать контракт и YAML `sonar: { properties_file, server_url, token_env, scanner: { image, context, transport, host_project_root, timeout, cache_volume } }`; image обязателен и закреплён digest из Task 1. При разрешении `${...}` сохранять canonical secret ref существующим способом. Проверять URL http(s), запрет userinfo, properties внутри project root, host mapping только в mount/auto. Клиентские inputs проверять существующими canonical policy roots, daemon-side mapping — отдельным endpoint-specific grant из sonar_mounts: абсолютный POSIX path, component-aware descendant, без .., до любого helper/container side effect. Не canonicalize Linux host path через Windows/runner FS. После policy grant соответствие файлов проверяет Task 4 на frozen daemon. Вне CI читать существующий git context; при его отсутствии Main с диагностикой. Не менять CiContext identity для handoff ради MR-полей. Добавить config tests denied grant и allowed remote path, отсутствующий на клиенте.
- [ ] Run обе команды; ожидается PASS. Commit: `feat: define Sonar scan configuration and context`.

### Task 3: Выбор входов, свойства и неизменность файлов

**Files:** Create `src/steps/sonar/inputs.rs`; Test `tests/sonar_inputs.rs`, `tests/fixtures/sonar/`.
**Interfaces:** `SonarInputs::collect(project_root: &Path, properties_file: &Path, policy: &HostPolicy) -> Result<SonarInputs, SonarError>`; методы `manifest()`, `verify_unchanged()`, `stage_copy(destination: &Path)`. Inputs хранит список разрешённых файлов, properties bytes и manifest SHA256, не credentials.

- [ ] Добавить failing tests: относительные EDT пути с пробелами сохраняются; properties bytes не переписываются; dirty/untracked исходники учитываются; default build/базы/.env не отправляются; явно указанный coverage в build включается; `../outside`, symlink/reparse escape и gitdir вне корня отклоняются с понятной диагностикой; смена исходника после collect обнаружена; secret key через escaped properties name не обходит запрет credentials.
- [ ] Run `cargo test --test sonar_inputs`; ожидается FAIL.
- [ ] Собрать manifest регулярных проектных файлов с существующими safe-path/exclusion primitives; properties читать стандартным Java-properties parser, если подходящего нет в зависимостях — добавить минимальную поддерживаемую библиотеку после проверки API/лицензии. Parser используется только для secret keys, источников/внешних report paths и controlled keys, не для повторной реализации scanner semantics. Поддержать sources/tests, generic coverage, externalIssuesReportPaths, BSL language server reportPaths; неизвестные специфические пути остаются ответственностью scanner и ошибка видима. Внешние входы вне корня в первом объёме отклонять, а не маппить автоматически. Явные отчёты в build разрешены; credentials всегда запрещены.
- [ ] Передавать SCM history минимально достаточным набором объектов/refs/index; не копировать .git/config с возможным token в origin, hooks, credentials. Проверять shallow checkout до отправки: в пользовательском запуске явно предупреждать о неполном blame/new-code и давать способ получить полную историю, не объявляя SCM полным; GitLab пример использует полную историю. Для PR проверять наличие target ref/common ancestor, при отсутствии отказывать с диагностикой вместо ложного PR результата. Linked worktree с внешним gitdir отклонять для copy с явным объяснением; mount не раскрывает внешний gitdir. Добавить тесты shallow warning и отсутствующего merge-base.
- [ ] Для mount не копировать дерево: read-only checkout и manifest до/после, drift делает результат ошибкой, ссылка не публикуется. Для copy stage snapshot единожды, проверить manifest после staging, scanner читает только staging. Задокументировать условие mount: checkout не редактировать во время анализа; verification обнаруживает drift, не заменяет filesystem snapshot.
- [ ] Run `cargo test --test sonar_inputs`; ожидается PASS. Commit: `feat: prepare verified Sonar input manifests`.

### Task 4: Docker lifecycle и оба transport

**Files:** Create `src/executor/sonar.rs`; Modify `src/executor/{mod,docker}.rs` только для общих primitives, `src/run_store.rs`; Test `tests/sonar_docker.rs`.
**Interfaces:** `SonarDockerExecutor::execute(request: SonarRunRequest, cancellation: CancellationToken) -> Result<SonarContainerOutput, SonarError>`; request содержит config Task 2, inputs Task 3, run ID/attempt, ProcessPort, layout, policy/redactions и независимые scanner Docker options (context/expected endpoint/expected scanner image ID); output содержит exit status, metadata bytes и redacted logs. `SonarResourceRecord` сохраняет endpoint/image ID, nonce, container/volume names, phase и cleanup state без token. `reconcile_sonar_resources(...)` использует только такой record и pinned endpoint. Precedence context: `sonar.scanner.context` → выбранный context приложения/CLI option → Docker current; не применять expected image ID образа 1С к scanner.

- [ ] Добавить ProcessPort fake tests: local Linux mount без копирования исходников (копирование sanitized SCM metadata разрешено); remote auto без host mapping выбирает copy; Windows доступный mount выбирает mount; явный неверный host mapping не даёт анализ пустого каталога; daemon сменился — отказ; env token value отсутствует в argv и durable state; create успел на daemon, ответ потерян — reconciliation находит owned container; чужой nonce не удаляется; cancellation останавливает контейнер; cleanup error удерживает запись; UID scanner имеет права на work/cache; чужой cache volume отвергнут до запуска root helper.
- [ ] Run `cargo test --test sonar_docker`; ожидается FAIL.
- [ ] Разрешить Docker executable/context существующими frozen identity primitives, исключив runner version probe и image 1С. `auto`: mount только для подтверждённого локального endpoint с проверенным host path, иначе copy; явный shared host root допускает mount после endpoint-specific policy grant Task 2 и проверки manifest через контейнер. Проверка mount inputs на daemon не читает и не экспортирует файлы вне разрешённого дерева; symlink escape отвергается. Использовать `--mount type=bind`, чтобы отсутствующий host path не создавал пустую папку. Не пробовать remote bind по клиентскому пути. Добавить fake test: host path отсутствует у клиента, но valid grant и совпавший manifest на daemon позволяют mount; denied grant не вызывает ни create, ни root helper.
- [ ] Реализовать отдельные owned work/source volumes. В mount режиме checkout `/usr/src` read-only, work volume writable; в copy режиме создать stopped helper, передать staged tree через `docker cp`, проверить файлы/manifest в volume. Init helper на том же pinned scanner image с UID 0 задаёт права только принадлежащим запуску work/source. Cache создаётся в namespace `v8-ci-sonar-cache-` с ownership/schema labels и привязкой к frozen daemon; существующий cache без совпадающих labels отвергать до root helper, не присваивать себе. Только подтверждённый собственный cache допускает init прав; не удалять его в cleanup. Scanner выполняется обычным UID образа. Не менять права checkout/чужих volumes и не запускать scanner от root.
- [ ] Управляемые аргументы: Docker workdir `/usr/src` задаёт base dir без `sonar.projectBaseDir`; `-Dproject.settings=<container properties path>`, `-Dsonar.working.directory=/v8-ci-sonar-work/analysis`, `-Dsonar.scanner.metadataFilePath=/v8-ci-sonar-work/report-task.txt`, `-Dsonar.qualitygate.wait=false`, server URL/context. `project.settings` несовместим с `sonar.projectBaseDir`: последний в properties отклонять с диагностикой, относительные project paths считать от `/usr/src`. SONAR_TOKEN передавать через `--env SONAR_TOKEN` с secret process environment, исключив другие inherited scanner args/options, способные поменять контракт. Добавить проверку args, что baseDir override отсутствует.
- [ ] До каждого daemon side effect писать intent/ownership; после create сохранять actual ID, запускать attach/wait и извлекать metadata до remove. Во всех фазах cancellation/timeout останавливают owned контейнер/helper, проверяют stop/remove; при неопределённости retain record и последующая reconciliation. Timeout create с немедленным inspect not found не считать доказательством отсутствия позднего create; добавить regression на этот случай. Persistent cache не удалять; временные source/work удалять после экспорта диагностики.
- [ ] Run `cargo test --test sonar_docker`; ожидается PASS. Commit: `feat: run isolated Sonar scanner containers`.

### Task 5: Результат отправки и GitLab reports

**Files:** Create `src/steps/sonar/{metadata,gitlab}.rs`; Modify `src/steps/sonar/mod.rs`, `src/run_store.rs`; Test `tests/sonar_steps.rs`.
**Interfaces:** `SonarSubmission { dashboard_url: Url, ce_task_id: String, ce_task_url: Url }`; `parse_metadata(bytes: &[u8], expected_server: &Url) -> Result<SonarSubmission, SonarError>`; `render_gitlab_reports(submission: &SonarSubmission) -> Result<GitLabSonarReports, SonarError>` возвращает annotations JSON и dotenv bytes. Публичный artifact: `results/sonar/sonar.scan/result.json`, raw metadata после проверки/редактирования и log в той же папке.

- [ ] Добавить failing tests: exit!=0 не публикует submission; exit0 без metadata/с duplicate keys/чужим origin/userinfo/non-http URL — ошибка; URL branch с URL-encoding сохраняется без пересборки project key; stale attempt metadata отклонена; result не содержит token; annotations label SonarQube и URL равны dashboardUrl; dotenv не допускает CR/LF injection.
- [ ] Run `cargo test --test sonar_steps metadata` и `cargo test --test sonar_steps gitlab`; ожидается FAIL.
- [ ] Реализовать ограниченный по размеру parser metadata и результат `{ status: "submitted", submission, input_manifest_sha256 }` только после успеха scanner и input checks. Не ждать ceTask/Quality Gate. На ошибке записать диагностический статус без ссылки; publish artifacts штатным RunStore с размером/SHA256.
- [ ] GitLab export в явно заданный CI export root внутри CI_PROJECT_DIR: `build/sonar/annotations.json`, `build/sonar/sonar.env`; dotenv key `V8_CI_SONAR_URL`. Не генерировать их вне GitLab, не оставлять старые успешные reports при новой попытке/ошибке. Atomic write, JSON serializer, разрешённый http(s) URL.
- [ ] Run команды выше; ожидается PASS. Commit: `feat: persist Sonar submission and GitLab links`.

### Task 6: Pipeline, планирование, handoff и CLI

**Files:** Modify `src/{planner,composition,lib,run_store,gui_preflight}.rs`, `src/composition/graph.rs`, `src/planner/{selection,layout}.rs`, `src/continuation/handoff.rs`, `src/domain/selection.rs`, `src/steps/mod.rs`; Test `tests/{planner,graph_pipeline,handoff,gui_protocol}.rs`, `tests/sonar_steps.rs`.
**Interfaces:** StepKind::SonarScan связывает Task 4 и Task 5; selection identity `sonar.scan`; handoff whitelist ровно `results/sonar/sonar.scan/` для проверенных result/metadata/log, без source/work/cache/token.

- [ ] Добавить failing tests: sonar-only pipeline не требует prepare/ИБ/runner 1С; graph sonar и prepare независимы; explicit needs на tests работает для внешних reports; MakeCf не получает неявную Sonar/QualityGate dependency; report.publish без tests сохраняет прежнюю валидацию; cleanup/notify учитывают терминальность sonar; selected subset без sonar не требует его token/Docker/properties; legacy порядок сохраняется.
- [ ] Добавить handoff tests: результат/ссылка импортируются без checkout и повторного scanner, tampered artifact отвергнут; continue с ещё не выполненным sonar без доступного checkout отклонён до Docker; источник не становится portable artifact. CLI JSON и текст показывают submitted/dashboardUrl, не «Quality Gate passed».
- [ ] Run `cargo test --test planner sonar`, `cargo test --test graph_pipeline sonar`, `cargo test --test handoff sonar`, `cargo test --test gui_protocol sonar`; ожидается FAIL.
- [ ] Интегрировать stage до общих infobase/runner probes и provisioning: вычислять требования выбранного плана, чтобы sonar-only не требовал установленной платформы 1С или готовой базы. Сохранить обычные probes для остальных stages. Использовать timeout/retry и logging существующего scheduler; результат продолжения переносить через штатный manifest. Экспорт GitLab выполнять в checkout invocation из Task 5 до handoff. Подключить retained Sonar resource record к штатным cleanup/clean/retention: неопределённые ресурсы запрещают удаление ownership record; reconciliation работает по run directory и pinned endpoint даже без checkout и token. Проверить это тестом terminal run с uncertain scanner cleanup.
- [ ] Run перечисленные команды и `cargo test --test config`; ожидается PASS. Commit: `feat: integrate Sonar scan with pipeline and handoff`.

### Task 7: GUI настройки, граф и ссылка результата

**Files:** Modify `gui/V8Ci.Gui/Configuration/{ConfigurationForm,ConfigurationDocument,ConfigurationFormView,FieldValidation}.cs`, `gui/V8Ci.Gui/Runs/{StageSelection,ResultSummary,HistoryIndex}.cs`, `gui/V8Ci.Gui/Views/RunViewModel.Observation.cs`, `gui/V8Ci.Gui/Execution/{CommandBuilder,ReadinessService}.cs`, `gui/V8Ci.Gui/Security/{PolicyBuilder,PolicyWorkspace}.cs`, нужные existing Run XAML bindings; Create `gui/V8Ci.Gui/Runs/SonarPublicationReader.cs`; Test `gui/V8Ci.Gui.Tests/{StageSelection,ConfigurationRoundtrip,HistoryAndResults}Tests.cs`, `SonarPresentationTests.cs`, `CommandBuilderTests.cs`/`ReadinessTests.cs`.
**Interfaces:** `SonarPublicationReader.ReadAsync(RunObservation run, IReadOnlyList<string> secrets, CancellationToken ct) -> Task<SonarPublicationResult>`; result имеет evidence flag, status, URL. Читает только Task 5 artifact с проверкой размера/SHA256 по образцу ReportPublicationReader.

- [ ] Добавить failing tests: YAML roundtrip без Sonar секции не создаёт её; transport/context/image/properties_file сохраняются; project key/source поля в форме не появляются; sonar.scan выбирается/виден в графе; submitted показывает «Отчёт отправлен, обработка в SonarQube» и действие «Открыть SonarQube»; failed/no evidence не показывают старую ссылку; испорченный checksum/опасный URI отклонены; история и продолженный запуск показывают сохранённую ссылку. Local executor + GUI context A + Docker current B без scanner override использует A, explicit scanner.context C использует C; sonar-only readiness не требует image/runner 1С. Policy roundtrip сохраняет endpoint-specific grants.
- [ ] Run `dotnet test gui/V8Ci.Gui.Tests/V8Ci.Gui.Tests.csproj --filter Sonar`; ожидается FAIL.
- [ ] Добавить инфраструктурные поля в существующую форму без отдельного мастера; включить token_env в существующее управление окружением/redactions. Передавать scanner context/expected endpoint/expected scanner image ID независимо от DockerImageReference executor 1С через CommandBuilder, CLI и readiness, соблюдая precedence Task 4. Не терять выбранный GUI context при local executor; не распространять scanner override на образ/endpoint 1С. Переиспользовать ResultLinks и вид результата существующего Allure, не расширять произвольное открытие URI. Добавить подпись stage в каталог/граф и consistent loading/reset результата при переключении запуска.
- [ ] Run фильтр выше и tests по roundtrip/selection/history; ожидается PASS. Визуально проверить существующие Run/Project формы в обычном и узком размере, ссылку и состояния отправки. Commit: `feat(gui): configure and display Sonar scans`.

### Task 8: GitLab пример с checkout и ссылками

**Files:** Modify `F:/1C/Projects/v8_ci_gitlab/{v8ci.yaml,.gitlab-ci.yml,sonar-project.properties,README.md}`; Modify `README.md`; Create `examples/sonarqube/v8ci.fragment.yaml`.
**Interfaces:** Потребляет schema Task 2 и stable reports Task 5. Job `v8_ci` публикует `artifacts:reports:annotations: build/sonar/annotations.json` и dotenv `build/sonar/sonar.env` для downstream consumers. Ссылка конкретной попытки — annotations на странице конкретного job. Дополнительный GitLab Environment исключён из первой версии после ревью: даже pipeline-specific environment может сохранить URL успешной попытки после failed retry.

- [ ] Проверить git status/AGENTS внешнего checkout перед правками, не затрагивать пользовательские изменения. Добавить sonar.scan перед report.publish в ci-local/ci-linux/ci-develop; release pipeline без scanner оставить без изменения. Для первого анализа внешние coverage/EDT reports не генерировать, поэтому sonar не зависит от tests.
- [ ] Подключить server URL, pinned scanner image/context и SONAR_TOKEN через env в Sonar YAML; выдать разрешение SONAR_TOKEN существующей policy, не добавляя secret value. Для checkout job задать `GIT_DEPTH: "0"`; при MR обеспечить target ref и common ancestor до scanner, не полагаться на default shallow clone. Вынести inline-комментарий `sonar.bsl.edt.enabled=true # ...` отдельно. Описать настройки окружения, отсутствие ожидания Quality Gate, обе transport схемы и асинхронность серверной обработки.
- [ ] Подключить reports к checkout job, сохранить существующие handoff artifacts и expiry. Environment не создавать; не прикреплять reports к пустому continuation job и не обещать кнопку pipeline overview. Документировать, что GitLab job annotations живут до expiry артефакта (у текущего job 1h), а ссылка/проект на SonarQube и сохранённый v8-ci результат сохраняются по своим срокам. Более длительное хранение GitLab reports не менять молча вместе с handoff retention; если это понадобится, отделить public presentation job без scanner от короткоживущего handoff.
- [ ] Проверить YAML локальным parser и `v8-ci validate --staged --before report.publish --ci-context gitlab` с тестовым CI environment и нужной policy; ожидается валидный plan с sonar.scan внутри первого сегмента. Для CI Lint API использовать только при доступном авторизованном read-only вызове; иначе явно отметить непроверенным.
- [ ] Commit отдельно в каждом checkout после `git diff --check`: `docs: demonstrate Sonar stage and GitLab reports`. Ничего не push.

### Task 9: Подтверждённое развёртывание и реальные пробы

**Files:** Server assets Task 1; Create `docs/sonarqube-acceptance-2026-10-26.md` (при другой дате исполнения использовать фактическую дату).
**Interfaces:** Потребляет Task 1 pinned versions и готовый CLI; produces redacted evidence: versions, API state, run IDs, реальные dashboardUrl/ceTaskId, Docker resource state. Credentials вне evidence.

- [ ] Прочитать целиком docker servers.md перед каждой серверной операцией и openssh.md до первого подключения, сверить pinned fingerprint/identity. Объявить target dockerman/192.168.1.59; точными read-only OpenSSH командами проверить Docker/Compose, limits, ports, ресурсы, существование /srv/sonarqube и его томов, runner executor и host checkout mapping (только нужные поля, без token из config.toml).
- [ ] На основании фактического discovery подготовить окончательные Compose/assets локально, точные полные PowerShell/OpenSSH команды копирования/установки JAR, pull/up, settings/backup при необходимости и rollback. Показать последствия/риски и получить подтверждение именно этого плана на dockerman до первой мутации; несовпадение hostkey/существующий deployment не обходить.
- [ ] Выполнить подтверждённый план, при первой ошибке остановить мутации и диагностировать чтением. Проверить database health, Sonar API UP, LAN HTTP, installed plugins API, свежие логи, сетевую доступность из scanner. Создать project analysis token/сменить admin password через согласованный безопасный способ; передать секрет только в env хранилище без вывода.
- [ ] До первого анализа с настоящим токеном закрыть замечание эксплуатации о HTTP: согласовать HTTPS с проверенным сертификатом/зашифрованный канал либо явно согласованное использование HTTP в доверенной LAN. При выборе TLS обновить design, адрес подключения, trust scanner и точные команды развёртывания до их согласования. Не считать защиту argv/logs шифрованием сетевого канала и не считать принятие HTTP риска подразумеваемым.
- [ ] Выполнить один реальный BSL-анализ v8_ci_gitlab в Linux mount режиме на dockerman с проверенным runner mapping; сохранить report-task/result URL, проверить server task в read-only API для приёмки (runtime stage по-прежнему не ждёт task). Проверить actual BSL rules/issues и branch plugin по выбранной ветке, а не только HTTP UP. Для mount/copy подтвердить наличие SCM blame; для PR — target ref/common ancestor и корректный new-code context, при отсутствии авторизованного MR сценария отметить его непроверенным.
- [ ] Проверить Windows Desktop mount при доступном checkout; forced copy на том же проекте; remote copy Windows → dockerman. Для каждого сравнить manifest/commit, наличие ссылки, отсутствие копирования исходников в mount и отсутствие остатков owned контейнеров/work volumes. Проверить timeout/отмену на контролируемой пробе и повторный запуск. Это серверные мутации: включить их точные команды в подтверждаемый план или получить отдельное подтверждение перед дополнительными пробами.
- [ ] Реальный GitLab pipeline запускать только после разрешённого push/запуска: проверить annotations на job, сохранить job/pipeline URL и совпадение analyzed SHA. Проверить последовательность success → failure, failed retry и два параллельных pipeline одной ветки: failed job не получает прежние annotations. Если разрешения нет — записать как непроверенный критерий, не выдавать локальную валидацию за GitLab acceptance. Не заявлять полное end-to-end завершение при непроверенных обязательных критериях.
- [ ] Commit только evidence без credentials: `docs: record Sonar deployment acceptance`.

### Task 10: Регрессия, ревью реализации и стандартный релиз

**Files:** Тесты и assets предыдущих tasks; release outputs только в `build/release`.
**Interfaces:** Финальная сборка текущей версии Cargo.toml; не менять версию, не tag/push/publish без запроса.

- [ ] Run `cargo fmt --check`, `cargo test`, `cargo clippy --all-targets -- -D warnings`. Ожидается PASS; existing integration tests с инфраструктурой запускать адресно и отражать skipped/недоступные сценарии. Не править посторонние regressions без объяснения. Полный GUI suite ниже запускать после сборки candidate: NativePublish/Packaging требуют реального publish output.
- [ ] Передать полный diff реализации свежему Sol high reviewer с design/plan/evidence; исправить подтверждённые существенные замечания и повторить затронутые проверки. Отдельно проверить policy/secret boundary, cancellation, no-copy mount, metadata/handoff и внешний GitLab checkout. Это ревью реализации, не подмена ревью данного плана.
- [ ] Проверить `docker info --format '{{.OSType}}'` == linux для локальной release сборки. Run из корня `./build-release.ps1`; стандартный каталог, без OutputDirectory. При locked EXE сообщить пользователю, не закрывать приложение автоматически.
- [ ] После сборки задать `$env:V8CI_GUI_PUBLISH_DIR = (Resolve-Path 'build/release/windows').Path`, `$env:V8CI_GUI_NATIVE_REPORT = Join-Path $env:TEMP ('v8-ci-sonar-native-' + [Guid]::NewGuid().ToString('N'))` (каталог ещё не создавать). Run `dotnet test gui/V8Ci.Gui.Tests/V8Ci.Gui.Tests.csproj`; ожидается PASS. Нужные workstation prerequisites проверить по соответствующим tests; недоступные инфраструктурные сценарии перечислить отдельно и не выдавать частичный suite за полный. Если исправления меняют приложение, повторить стандартную сборку и затронутые проверки на новом candidate.
- [ ] Проверить `build/release/windows/v8-ci.exe`, `v8-ci_gui.exe`, `linux/gnu/v8-ci`, `linux/musl/v8-ci`, SHA256 и `v8_ci_v<package.version>.zip`; сравнить checksum и содержимое ZIP, smoke CLI и GUI актуальных EXE. В evidence указать SHA исходников, проверки и пути артефактов, реальные ограничения.
- [ ] `git diff --check`, `git status --short` в обоих checkout; commit оставшейся документации, передать пути EXE/ZIP и ссылки Sonar/GitLab. Не объявлять deployment успешным только по exit code сборки.

## Самопроверка плана и границы авторизации

Spec sections server/config/transport/lifecycle/results/GUI/GitLab/acceptance
соответствуют Tasks 1/9, 2, 3/4, 4, 5/6, 7, 8/9, 10. Review Focus покрыт
проверками Tasks 2–5. В design есть формулировка «неизменяемый набор»:
для copy обеспечивается staging snapshot, для mount без копирования успешный
результат принимается только при совпадении manifest до/после; редактирование
checkout во время scanner запрещено и диагностируется. Это практическое
уточнение, а не обещание атомарного filesystem snapshot.

Этот документ планирует реализацию; текущий запрос пользователя разрешает
составление и ревью плана. Сервер, приложение и внешний пример на этом этапе
не изменяются. До реализации пользователь рассматривает результат ревью и
выбирает native либо subagent-driven исполнение.

## Обязательные уточнения реализации и приёмки

Эти требования входят в Tasks 3/4/9 и имеют приоритет над общей
формулировкой «read-only checkout» выше. Они закрывают ранее найденные
проблемы token в argv штатного entrypoint и разных доступных входов
в mount/copy. Закрытие замечания в плане не означает проверку реализации.

- [ ] **Tasks 3/4 — единый набор входов.** До mount проверить всё открываемое scanner дерево, а не только hashes разрешённых файлов. В первой версии mount допускается для чистого checkout: вне `.git` нет файлов, исключённых из manifest. `.git` перекрывается read-only отдельным owned volume с разрешёнными SCM metadata из Task 3, без config/hooks. Копируются только SCM metadata, исходники не копируются. SCM volume подчиняется тем же intent/ownership/cleanup правилам Task 4. Если безопасный view не получается, `auto` до scanner выбирает copy с диагностикой, явный `mount` отклоняется. Универсальную систему mounts для каждого файла не добавлять.
- [ ] **Tasks 3/4 — regression.** Тест с `sonar.sources=.`, `build/generated.bsl`, `.env` и credential origin: auto выбирает copy, forced mount отказывает; чистый checkout с sanitized SCM допускает mount. После отправки drift отменяет локальный успешный результат и публикацию ссылки, однако уже отправленный серверный task эта проверка не отменяет. Это явно документируемый предел mount; неизменяемый набор обеспечивает copy.
- [ ] **Task 4 — token env only.** Запускать с `--entrypoint /opt/sonar-scanner/bin/sonar-scanner`: штатный entrypoint закреплённого образа превращает SONAR_TOKEN в `-Dsonar.token=...`, прямой CLI читает переменную нативно. Явно задать writable SONAR_USER_HOME на owned cache либо work volume, не полагаясь на пропущенный entrypoint. Fake test проверяет entrypoint override. Не передавать token helper контейнерам, которым он не нужен.
- [ ] **Task 9 — реальные проверки исправлений.** Mount проба использует чистый checkout и sanitized SCM overlay; отдельная проба проверяет auto→copy и отказ forced mount при `.env`/generated outputs. Во время реального анализа проверить отсутствие значения тестового token в argv scanner/JVM и логах, выводя только boolean результат без process dump или секрета. Проверить, что обход entrypoint сохраняет работоспособность scanner и права work/cache. Включить эти пробы в согласуемые точные серверные команды.

Источники для технических решений:
- [Entrypoint закреплённого scanner image](https://github.com/SonarSource/sonar-scanner-cli-docker/blob/12.3.0.4285_8.1.0/bin/entrypoint.sh).
- [SonarScanner CLI](https://docs.sonarsource.com/sonarqube-server/analyzing-source-code/scanners/sonarscanner).
- [Git checkout для анализа](https://docs.sonarsource.com/sonarqube-server/analyzing-source-code/scanners/scanner-environment/verifying-code-checkout-step).
- [GitLab annotations](https://docs.gitlab.com/ci/yaml/artifacts_reports/#artifactsreportsannotations).

## Ревью плана — 2026-10-26

Два независимых reviewer GPT-6 Sol/high проверили план по design,
текущим контрактам приложения и Compose/example файлам. Код и сервер
в рамках этого ревью не изменялись; фактическая приёмка остаётся Task 9.

- **Архитектура:** открытых P1/P2 не найдено. Проверены отдельная Docker
  identity scanner, mount/copy по видимости файлов daemon, SCM, свойства
  проекта, результат/CLI/GUI/handoff, per-job GitLab annotations и cleanup.
- **Эксплуатация:** одно открытое замечание P2 — передача analysis token по
  выбранному HTTP LAN URL. Env-only, redactions и entrypoint override
  защищают другие границы и не шифруют сетевой запрос. До первого реального
  анализа Task 9 должен зафиксировать решение: HTTPS с проверенным
  сертификатом/зашифрованный канал либо явно согласованное использование
  HTTP в доверенной LAN. Нельзя автоматически считать этот риск принятым.
  TLS не включать в реализацию молча: это изменение текущей границы design.
  Других подтверждённых P1/P2 по эксплуатации reviewer не нашёл.
- **Редакционное P3:** прежние разрозненные итоги ревью сведены в этот
  раздел; обязательные исправления сохранены выше.

**Вердикт:** план технически проработан для реализации. Перед анализом с
настоящим токеном требуется закрыть решение о транспортной защите.
Это отдельный открытый вопрос приёмки, а не подтверждение готовности
текущего кода, deployment или GitLab pipeline.

Решение по транспорту закрыто 26.10.2026: пользователь явно подтвердил
«Да, разворачивай; HTTP допустим в доверенной LAN». Реальное состояние
deployment отражено в `docs/sonarqube-acceptance-2026-10-26.md`;
приёмка scanner и GitLab учитывается отдельно.
