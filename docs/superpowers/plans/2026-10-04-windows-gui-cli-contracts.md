# CLI-контракты Windows GUI — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal:** Добавить в v8-ci проверяемый машинный интерфейс для WPF, сохранив обычный CLI.

**Architecture:** Небольшие модули протокола и preflight подключаются к существующей композиции в `src/lib.rs`. Scheduler, process port, run store и cleanup используются повторно. Все решения об исполнении и terminal state остаются в CLI.

**Tech Stack:** Rust 1.98, edition 2024; serde/serde_json, tokio, существующий CancellationToken и ProcessPort; текущие test fixtures.

**Spec:** [Спецификация](../specs/2026-10-04-windows-gui-design.md), [общий план](2026-10-04-windows-gui-implementation.md).

## Global Constraints

- JSONL событий/управления и JSON clean имеют `protocol: 1`.
- `--gui-events` — stdout только JSONL, человекочитаемый журнал — stderr. `--gui-control` читает stdin JSONL `{ "protocol": 1, "command": "cancel" }`.
- Отмена адресована конкретному процессу CLI; EOF ничего не отменяет. Не использовать общий Ctrl+C для других процессов.
- `--docker-context NAME` передаётся явно в каждую Docker-операцию. Нельзя заменять его только DOCKER_CONTEXT: ProcessPort очищает окружение.
- `--expected-docker-image-id` и `--expected-docker-endpoint` проверяются до probe/контейнера; run snapshot и handoff сохраняют исходный immutable ID. Endpoint текущего принимающего хоста фиксируется отдельно от identity исходного хоста.
- Разрешённые container env значения передаются Docker client через ProcessRequest.env, argv содержит только `--env NAME`, без `NAME=value`; это действует для executor env, command env и runner probe. Логи/Debug остаются redacted.
- `validate --staged` не создаёт run store, базу, контейнер, reservation или handoff.
- `clean --json` несовместим с `--gui-events`; частичный обход/ошибки не дают `complete: true`.
- Поддерживаемый runner — минимум `0.11.2`; текущая поддержка schema v2 сохраняется. v1 не мигрируется автоматически.

## Review Focus

1. Отмена до создания run store — отменяется invocation без выдуманного run_id; C2.
2. Один процесс получает cancel, соседний продолжает работать; C2.
3. Контекст Docker с тем же именем и другим endpoint не принимается как прежняя среда cleanup; C3.
4. Неполный staged handoff либо отсутствующий immutable ID не проходит preflight; C3/C4.
5. Ошибка доступа к одной папке clean не превращается в успешный полный preview; C5.

---

## Карта файлов и общий контракт

- `src/gui_protocol.rs` — сериализуемые events/control и writer; `src/gui_preflight.rs` — readonly staged preflight; `src/clean_report.rs` — машинный результат clean. Экспортировать из `src/lib.rs`.
- `src/cli.rs`, `src/main.rs`, `src/lib.rs` — параметры и подключение в существующие команды без глобального рефакторинга.
- `src/executor/docker.rs`, `src/run_store.rs`, `src/continuation/handoff.rs`, `src/continuation/identity.rs` — явная Docker identity.
- `tests/gui_protocol.rs`, `tests/gui_docker.rs`, `tests/gui_preflight.rs`, `tests/clean_json.rs` — новые проверки границ; существующие tests продолжат проверять прежний CLI.
- `tests/fixtures/gui/` — JSON contracts и fake Docker/runner; `docs/gui-cli-protocol.md` — публичный контракт.

C1 фиксирует wire DTO в документации и fixtures: event `{protocol,event,...}`. `run-started` содержит `run_id` и абсолютный `run_root`; `invocation-finished` содержит числовой `exit_code` и необязательный `run_id`. Event не заменяет terminal state в `run.json`. Неизвестные дополнительные поля разрешены; неизвестный protocol запрещён. DTO clean: `protocol`, `command`, `dry_run`, `older_than_seconds`, `complete`, `roots[]`, `actions[]`, `counters`, `diagnostics[]`; root содержит root_id, абсолютный path и kind (local/managed); action содержит run_id, root_id, абсолютный path, outcome и optional size_bytes. Счётчики deleted/skipped/failed и nullable размеры не подменяют неизвестное нулём. Существующие error codes сохраняются.

### C1. Версионируемый контракт и совместимость

**Files:** Create `src/gui_protocol.rs`, `docs/gui-cli-protocol.md`, `tests/gui_protocol.rs`, `tests/fixtures/gui/run-started.json`, `tests/fixtures/gui/invocation-finished.json`; Modify `src/cli.rs`, `src/lib.rs`.

**Interfaces:** Consumes существующий `Cli` из `src/cli.rs`. Produces `GuiEvent`, `GuiControl`, `GuiEventWriter::emit(&mut self, event: &GuiEvent) -> std::io::Result<()>`; поля wire DTO определены выше. Добавляет global `--gui-events`, `--gui-control`; соответствующие Docker/staged/json параметры вводятся в задачах-владельцах. Поддержку GUI проверять через `--version` и наличие необходимых флагов в root/command `--help`; при несовместимости не запускать изменяющие команды.

- [x] Написать `protocol_one_roundtrip` и `reject_unknown_control_protocol`: `assert_eq!(value["protocol"], 1); assert_eq!(value["event"], "run-started"); assert!(parse_control(r#"{"protocol":2,"command":"cancel"}"#).is_err());`. `parse_control(line: &str) -> Result<GuiControl, String>` определить здесь; ошибки не включают исходную строку с потенциальным секретом.
- [x] Выполнить `cargo test --test gui_protocol protocol_one_roundtrip`; ожидается FAIL до появления DTO/writer.
- [x] Реализовать DTO, `parse_control` и flush после каждой строки, fixtures и документацию; добавить Clap-флаги, проверить help обычных команд. До C2 флаги не обещают работающую отмену; выпуск CLI только после C6.
- [x] Выполнить `cargo test --test gui_protocol` и `cargo test --test cli`; ожидается PASS, прежние invocations совместимы.
- [x] `git add src/gui_protocol.rs src/cli.rs src/lib.rs tests/gui_protocol.rs tests/fixtures/gui docs/gui-cli-protocol.md`; `git commit -m "feat(cli): define GUI protocol contracts"` (команды выполнять отдельно).

### C2. События, pre-store cancel и адресное управление

**Files:** Modify `src/gui_protocol.rs`, `src/main.rs`, `src/lib.rs`, `tests/gui_protocol.rs`; Create `tests/fixtures/gui/fake-slow-runner.rs`.

**Interfaces:** Consumes C1 `GuiEventWriter`/`parse_control`. Produces `read_gui_control(reader: impl tokio::io::AsyncBufRead + Unpin, cancel: tokio_util::sync::CancellationToken) -> impl Future<Output = ()>`; используется тот же token, который уже отменяет execution/cleanup. Подключение к validate/run/continue/cleanup с самого старта invocation.

- [x] Написать `cancel_before_store_has_no_run_id`, `cancel_is_process_scoped`, `staged_invocation_finish_is_not_run_terminal`, `stdin_eof_does_not_cancel`. Assertions: `assert!(!run_root.exists()); assert!(cancelled.events.iter().all(|e| e.run_id().is_none())); assert!(other_process.is_running()); assert_eq!(event["event"], "invocation-finished"); assert_ne!(stored_state, "completed");`. Запускать реальных двух дочерних CLI с fake runner; stdout разобрать как JSONL, а не искать строки.
- [x] Выполнить `cargo test --test gui_protocol cancel_before_store_has_no_run_id`; ожидается FAIL по отсутствующему событию/отмене.
- [x] Реализовать stdin reader, idempotent cancel, безопасные сообщения malformed/unknown control; emit run-started сразу после фиксации root/UUID и invocation-finished на всех путях выхода. Ошибки до store не выдумывают UUID. Перенаправить human progress в stderr в GUI mode; не обещать control для plan/clean.
- [x] Выполнить `cargo test --test gui_protocol`, `cargo test --test e2e_cli`, `cargo test --test continuation`; ожидается PASS; каждый event — отдельная валидная строка, без секретов.
- [x] `git add src/gui_protocol.rs src/main.rs src/lib.rs tests/gui_protocol.rs tests/fixtures/gui/fake-slow-runner.rs`; `git commit -m "feat(cli): stream GUI events and scoped cancellation"`.

### C3. Docker context и неизменяемый image ID

**Files:** Modify `src/cli.rs`, `src/executor/docker.rs`, `src/executor/mod.rs`, `src/lib.rs`, `src/run_store.rs`, `src/continuation/handoff.rs`, `src/continuation/identity.rs`, `tests/executor.rs`; Create `tests/gui_docker.rs`, `tests/fixtures/gui/fake-docker.rs`.

**Interfaces:** Produces `DockerIdentity { context: String, endpoint: String, image_id: String }` в `src/executor/docker.rs`; `async fn resolve_docker_identity(port: &dyn ProcessPort, executable: &std::path::Path, cwd: &std::path::Path, context: Option<&str>, image: &str, expected_id: Option<&str>, expected_endpoint: Option<&str>, cancellation: CancellationToken) -> Result<DockerIdentity, ExecutorError>`. Использовать существующие ProcessPort, ExecutorError и CancellationToken, новую зависимость для ошибок не добавлять. `--docker-context` для validate/run/continue/cleanup; `--expected-docker-image-id` для validate/run/continue; `--expected-docker-endpoint` для validate/run/continue/cleanup. Endpoint — каноническая строка Docker Endpoints.docker.Host из context inspect, сравнивается с readiness snapshot до probe/container. C4 использует тот же resolver. DTO snapshot/handoff дополняются optional identity для чтения старых записей; новый staged Docker запуск требует identity.

Private `docker_run_environment(executor_env: &BTreeMap<OsString, OsString>, command_env: &BTreeMap<OsString, OsString>, policy: &HostPolicy) -> BTreeMap<OsString, OsString>` фильтрует allowed_env и объединяет значения (command перекрывает executor, пустое остаётся пустым). Полученная map одновременно определяет имена `--env NAME` и ProcessRequest.env для docker run/probe; SystemProcessPort уже применяет env после env_clear. Не заполнять env inspect/cleanup секретами, если они им не нужны. Не допускать изменения выбранного Docker endpoint через пользовательские Docker control env: явный context остаётся обязательным, конфликтующие служебные переменные диагностировать. Существующие with_env_redactions/ProcessSensitivity используются для защиты журналов и Debug.

- [x] Написать `all_docker_calls_use_selected_context`, `changed_tag_fails_before_container`, `same_context_and_image_changed_endpoint_fails_before_probe`, `continue_rejects_missing_or_changed_image_id`, `cleanup_rejects_changed_endpoint`. Assertions над argv fake Docker: `assert_eq!(&args[..2], &["--context", "test-context"]); assert_eq!(container_create_count, 0); assert_eq!(probe_count_after_endpoint_change, 0); assert_eq!(handoff.image_id, original_id); assert_eq!(cleanup_remove_count, 0);`. Endpoint race fixture сохраняет имя context и image ID, изменяет только endpoint после readiness. Добавить fake-ProcessPort regression `docker_secrets_are_env_only_for_executor_command_and_probe`: `assert_eq!(request.env.get(OsStr::new("CI_PASSWORD")), Some(&OsString::from(secret))); assert!(request.args.windows(2).any(|p| p == [OsString::from("--env"), OsString::from("CI_PASSWORD")])); assert!(!argv_text.contains(secret)); assert!(!logged_text.contains(secret)); assert!(!debug_request.contains(secret)); assert!(!request.env.contains_key(OsStr::new("DENIED_SECRET")));`. Отдельно executor/probe env, command override и empty value; inspect/cleanup не получают secret env. Проверить inspect, probes, run и cleanup, включая неуспешную ветку.
- [x] Выполнить `cargo test --test gui_docker changed_tag_fails_before_container`; ожидается FAIL из-за отсутствия expected-ID проверки.
- [x] Реализовать context argv для всех вызовов, сравнение expected endpoint до probe/container, immutable ID snapshot и handoff integrity. В docker_run_args/insert_command_env убрать построение `NAME=value`; перейти на единый docker_run_environment и ProcessRequest.env для run/probe, argv с именами, сохранить policy filtering/override и redaction. Новый continue использует исходный ID, на другом хосте выбирается явный принимающий context и проверяются тот же ID и endpoint readiness принимающего хоста (он не обязан совпадать с исходным endpoint). Cleanup использует сохранённый context/endpoint; несоответствие диагностируется до удаления. Для старой истории без identity запретить неоднозначное удаление через другой daemon; потребовать явно подтверждённое сопоставление окружения.
- [x] Выполнить `cargo test --test gui_docker`, `cargo test --test executor`, `cargo test --test handoff`, `cargo test --test continuation`; ожидается PASS. Docker daemon integration отложена в C6; fake argv не доказывает daemon execution.
- [x] Добавить перечисленные файлы и `git commit -m "feat(cli): pin Docker execution context and image identity"`.

### C4. Readonly staged preflight

**Files:** Create `src/gui_preflight.rs`, `tests/gui_preflight.rs`; Modify `src/cli.rs`, `src/lib.rs`, `src/config/validate.rs`, `src/runner/effective.rs`.

**Interfaces:** Consumes C3 resolver, существующие config/runner validation и continuation identity. Produces `async fn validate_staged(request: StagedPreflightRequest, port: &dyn ProcessPort, cancellation: CancellationToken) -> Result<(), AppError>`; `StagedPreflightRequest` содержит config_path, policy_path, profile, pipeline, context/ci_context, through, handoff_in/out, docker_context, expected_image_id, expected_endpoint. Все пути — PathBuf, profile/pipeline/through — String, необязательные значения — Option; inline context использует существующий тип CI context. `validate --staged` принимает ту же комбинацию параметров, что будущий run/continue; mutually exclusive проверяет Clap. Новые ошибки добавить в существующий AppError, не вводить второй framework ошибок.

- [x] Написать `preflight_does_not_allocate`, `external_projectbound_path_rejected`, `invalid_handoff_rejected`, `missing_secret_reference_rejected`: `assert_eq!(before_tree, after_tree); assert_eq!(runner_mutating_calls, 0); assert_eq!(docker_create_calls, 0); assert!(diagnostics.contains("handoff"));`. Probe версий/образа разрешён, изменения ресурсов запрещены.
- [x] Выполнить `cargo test --test gui_preflight preflight_does_not_allocate`; ожидается FAIL до реализации.
- [x] Реализовать только проверку путей/ProjectBound, policy/roots/lease/runner-instance, ссылок env, handoff и image identity, используя существующие проверки. Через GUI нельзя обходить обычную CLI validation. Не создавать временную сборку ради проверки.
- [x] Выполнить `cargo test --test gui_preflight`, `cargo test --test config`, `cargo test --test runner_contract`; ожидается PASS.
- [x] Добавить перечисленные файлы и `git commit -m "feat(cli): add readonly staged preflight"`.

### C5. JSON preview и результат clean

**Files:** Create `src/clean_report.rs`, `tests/clean_json.rs`, `tests/fixtures/gui/clean-preview.json`; Modify `src/cli.rs`, `src/lib.rs`, `src/run_store.rs` (включая внутренние unit tests).

**Interfaces:** Produces `CleanJsonReport`/`CleanAction` по C1 wire contract и `write_clean_report(report: &CleanJsonReport, writer: impl std::io::Write) -> std::io::Result<()>`. Существующий `run_store::CleanReport` не переименовывать: wire DTO строить из расширенного результата sweep, не human log. Добавить private `RunStore::clean_managed_with_scan(policy: &ContinuationPolicy, options: &CleanOptions, scan: &dyn Fn(&Path) -> Result<Vec<PathBuf>, RunStoreError>) -> Result<CleanReport, RunStoreError>` в src/run_store.rs; production `clean_managed` передаёт `read_directories_streaming`. Только directory enumeration проходит через callback; canonical/reparse/lease/delete проверки остаются production. Unit tests того же модуля могут подставить ошибку для одного project directory без публичного fault flag. `clean --json` поддерживает существующие older-than/root-id/dry-run.

- [x] В `tests/clean_json.rs` написать `preview_is_complete_only_after_full_scan`, `execution_rechecks_new_active_run`, `json_conflicts_with_events`. В unit tests `src/run_store.rs` написать `scan_error_disables_delete_preview`, callback возвращает RunStoreError для одного project directory; проверить wire conversion: `assert_eq!(report["protocol"], 1); assert_eq!(report["complete"], false); assert!(report["counters"]["failed"].as_u64().unwrap() > 0); assert!(new_active_root.exists());`. Active/retained skip не делает complete=false; inaccessible root делает.
- [x] Выполнить `cargo test --lib scan_error_disables_delete_preview`; ожидается FAIL до seam/wire DTO. Не использовать права Windows, зависящие от администратора.
- [x] Реализовать JSON DTO, absolute root/action paths, optional sizes, counters, scoped dry-run и фактическое повторное решение sweep. Ошибка до report возвращает ненулевой код и stderr. cleanup ресурса остаётся отдельной командой и не получает выдуманный dry-run.
- [x] Выполнить `cargo test --lib scan_error_disables_delete_preview`, `cargo test --test clean_json`, `cargo test --test run_store`, `cargo test --test cli`; ожидается PASS.
- [x] Добавить перечисленные файлы и `git commit -m "feat(cli): expose structured clean preview and outcome"`.

### C6. Проверка совместимости и выпуск CLI-контракта

**Files:** Modify `docs/gui-cli-protocol.md`, `tests/release_and_integrations.rs`, `README.md`; Create `tests/fixtures/gui/contract-manifest.json`. Версию `Cargo.toml`/lock и release notes изменить по принятому в репозитории порядку выпуска, не выпускать tag без отдельного запроса.

**Interfaces:** Produces manifest protocol=1 с необходимыми флагами, именами событий, fixtures и минимальной версией CLI для выпуска GUI; GUI G7 читает этот manifest как ресурс, а реальные флаги проверяет в help. Consumes C1–C5.

- [x] Написать `gui_contract_manifest_matches_help_and_fixtures`: `assert_eq!(manifest.protocol, 1); assert!(run_help.contains("--expected-docker-image-id")); assert!(validate_help.contains("--staged")); assert!(clean_help.contains("--json"));`. Также проверить обычный human stdout без GUI flags и совместимость существующих run/handoff fixtures.
- [x] Выполнить `cargo test --test release_and_integrations gui_contract_manifest_matches_help_and_fixtures`; ожидается FAIL до manifest.
- [x] Зафиксировать полный протокол, errors/EOF/cancel semantics, версии, команды и fixtures. Проверить, что credentials не сериализуются в events/snapshot/report. Добавить пример WPF-compatible invocation без значений секретов.
- [x] Выполнить отдельно `cargo fmt --check`, `cargo clippy --all-targets -- -D warnings`, `cargo test`, `cargo build --release`. Ожидается exit 0. С доступным daemon выполнить Docker integration из существующего `tests/docker_integration.rs` по его правилам; подтвердить два context/ID сценария C3 на отдельном безопасном стенде. Если окружения нет, записать ограничение и не считать интеграцию проверенной.
- [x] Добавить только изменённые файлы C6 и `git commit -m "test(cli): verify Windows GUI contract compatibility"`.
