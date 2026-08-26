# v8-ci Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use `subagent-driven-development` (recommended) or `executing-plans` to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Создать кроссплатформенный Rust CLI `v8-ci`, который исполняет короткие CI-pipeline проектов 1С через публичный CLI `v8-runner`, подготавливает файловые и серверные ИБ и публикует результаты.

**Architecture:** Один binary crate с небольшими модулями по границам ответственности: typed config, planner/scheduler, process/executor, `v8-runner` contract, infobase providers и встроенные steps. Все внешние процессы проходят через один cancellable process port; Docker используется через установленный Docker CLI, без SDK и plugin framework.

**Tech Stack:** Rust 2021, Tokio/tokio-util, async-trait, Clap, Serde/serde_yaml/serde_json, camino+serde, thiserror, tracing, reqwest+rustls, uuid, chrono, sha2, fs2, semver; `process-wrap` и `windows-sys` для Windows Job Object; assert_cmd, predicates и tempfile для тестов.

**Spec:** `docs/specs/2026-08-22-v8-ci-design.md`

## Global Constraints

- `v8-runner` вызывается только как внешний процесс с `--json-message --no-color`; его Rust-модули не подключаются как crate.
- Первая версия использует `max_parallel: 1`, но planner и scheduler хранят готовые узлы независимо от этого значения.
- Внешний DSL остаётся коротким; внутренние safety-настройки не переносятся в каждый step.
- File provider поддерживает `Empty`, `.1CD` и `.dt`; server provider принимает только `.dt` и три заранее зарегистрированных CI Ref.
- `.dt` обрабатывается Designer `/RestoreIB` и `/DumpIB`; CF для `* / IBCMD` выпускается через `v8-runner build` + `ibcmd infobase config save`.
- Исходный проект монтируется read-only; все изменяемые данные находятся в `build/v8-ci/<run-id>`.
- Каждый file run заново разворачивает ИБ под своим `<run-id>`; перед exit `0` все `1Cv8.1CD`, `.dt` и `ibcmd-data` запуска обязательно удаляются, а seed остаётся неизменным.
- Локальный live seed находится в `F:\1C\Projects\v8-ci\build\ib\1Cv8.1CD`; acceptance-пользователь — `Admin`, поле password отсутствует.
- Секреты не попадают в plan, логи, diagnostics и `run.json`; repository env/mount requests ограничиваются внешней host policy.
- Подстановки конфигурации читают только имена переменных, административно разрешённые `HostPolicy`; origins интеграционных endpoint-ов должны быть доверенными. Недоверенный pipeline не может выполнять live publication.
- Публикации используют `PublishMode::{Disabled, DryRun, Live}`: acceptance выполняется в `Disabled`/`DryRun`, а `Live` требует trusted host policy. `DryRun` записывает intended remote actions и evidence, не отправляя запросов.
- Неизвестный JSON contract `v8-runner`, несовпадение envelope/process status и неуспешный `external_epf_wait` являются infrastructure failure.
- Код runtime boundaries возвращает `Result`; runtime `unwrap`/`expect` запрещены.
- После каждой задачи выполняются `cargo fmt --check`, `cargo clippy --all-targets -- -D warnings` и релевантные тесты.

---

## Preflight amendments

- [x] Task 1 вводит domain `AppExitCode`; разрешение `HostPolicy` начинается в Task 2.
- [x] Task 2 отделяет static validation и runtime-probe port от executor implementation; Task 6 вводит минимальный runner identity.
- [x] `exec`, run lease, cancellable scheduler contracts и provider-neutral `PreparedInfobase` объявлены до их consumers.
- [x] Уточнены trusted config interpolation/endpoints, `PublishMode`, CrossProcessLock, durable dirty markers и межхостовые lock semantics.
- [x] Task 12 разбит на внутренние TDD slices, а Task 13 разделяет local deliverables от opt-in server/SPPR external actions.
- [x] Исправлены ownership `AppError`, duplicate `tests/process.rs` и pinned `cargo-audit` release tooling.

---

## File Map

```text
Cargo.toml, Cargo.lock                 crate и зафиксированные зависимости
src/main.rs                           process exit и запуск CLI
src/lib.rs                            публичные модули для integration tests
src/cli.rs                            clap contract validate/plan/run
src/config/{mod,model,load,validate}.rs typed DSL, env interpolation, host policy
src/domain/{mod,step,plan,state}.rs    IDs, DAG, состояния и exit aggregation
src/planner.rs                        построение зависимостей и terminal fan-in
src/scheduler.rs                      ready queue, StepOrdinal, cancellation
src/run_store.rs                      run root, atomic JSON и артефакты
src/process/{mod,port,system}.rs       argv-only process contract и process tree
src/executor/{mod,local,docker}.rs     executor contexts и path mapping
src/runner/{mod,envelope,compat,effective}.rs JSON contract и effective config
src/infobase/{mod,file,bsp,designer,server,lock}.rs providers и lifecycle ИБ
src/steps/{mod,prepare,test,make_cf,exec}.rs built-in step implementations
src/integrations/{mod,allure,gitflic,telegram}.rs начальные adapters
src/metrics.rs                         duration/outcome metrics из run state
tests/                                 CLI, contract и provider integration tests
```

Не создавать отдельные crates, dynamic plugin API, Docker SDK, database или web server: в первой версии они не дают проверяемой пользы.

### Task 1: Binary crate и стабильный CLI contract

**Files:**
- Create: `Cargo.toml`
- Create: `src/lib.rs`
- Create: `src/main.rs`
- Create: `src/cli.rs`
- Create: `src/domain/mod.rs`
- Create: `tests/cli.rs`

**Interfaces:**
- Produces: `cli::Cli`, `cli::Command::{Validate, Plan, Run}`, `domain::AppExitCode::{Success, Test, Config, Infra, Cancelled}`, `pub async fn run_cli(Cli) -> Result<AppExitCode, AppError>`; `AppError` определён в `src/lib.rs`.

- [x] **Step 1: Написать падающие CLI-тесты**

```rust
#[test]
fn exposes_three_commands() {
    for name in ["validate", "plan", "run"] {
        Command::cargo_bin("v8-ci").unwrap()
            .arg(name).arg("--help")
            .assert().success();
    }
}

#[test]
fn run_requires_pipeline_without_default_config() {
    Command::cargo_bin("v8-ci").unwrap().arg("run")
        .assert().failure().code(2);
}
```

- [x] **Step 2: Запустить тест и подтвердить RED**

Run: `cargo test --test cli`
Expected: FAIL, binary `v8-ci` отсутствует.

- [x] **Step 3: Добавить минимальный crate и Clap-модель**

```rust
#[derive(clap::Parser)]
pub struct Cli {
    #[arg(long, default_value = "v8ci.yaml")]
    pub config: PathBuf,
    #[arg(long, env = "V8_CI_POLICY")]
    pub policy: Option<PathBuf>,
    #[command(subcommand)]
    pub command: Command,
}

#[derive(clap::Subcommand)]
pub enum Command {
    Validate { #[arg(long)] profile: Option<String> },
    Plan { pipeline: String, #[arg(long)] profile: Option<String> },
    Run {
        pipeline: Option<String>,
        #[arg(long)] profile: Option<String>,
        #[arg(long)] keep_failed_infobase: bool,
    },
}
```

`Cargo.toml` сразу фиксирует `tokio-util`, `async-trait`, `semver`, `camino` с `serde1`, а в `target.'cfg(windows)'.dependencies` — `process-wrap` с `job-object` и `windows-sys`. Он также объявляет features `docker-integration` и `live-1c` для реальных suites. Только `main` преобразует `AppExitCode::{Success, Config, Test, Infra, Cancelled}` в `std::process::ExitCode` `0/2/1/3/130`; до появления runtime `validate` возвращает понятную typed error, а не panic. Task 1 лишь разбирает optional `--policy`/`V8_CI_POLICY` и никогда не ищет policy-файл внутри workspace; `HostPolicy::deny_all()` и загрузка policy начинаются в Task 2. `--keep-failed-infobase` действует только для неуспешного file run и никогда не отключает cleanup после успеха.

- [x] **Step 4: Проверить CLI и качество**

Run: `cargo test --test cli`

Run: `cargo fmt --check`

Run: `cargo clippy --all-targets -- -D warnings`

Expected: каждая команда завершается успешно.

- [x] **Step 5: Commit**

```bash
git add Cargo.toml Cargo.lock src/lib.rs src/main.rs src/cli.rs src/domain/mod.rs tests/cli.rs
git commit -m "feat: add v8-ci command line shell"
```

### Task 2: Typed config, interpolation и host policy

**Files:**
- Create: `src/config/mod.rs`
- Create: `src/config/model.rs`
- Create: `src/config/load.rs`
- Create: `src/config/validate.rs`
- Create: `tests/config.rs`
- Create: `tests/fixtures/config/minimal-file.yaml`
- Create: `tests/fixtures/config/server.yaml`

**Interfaces:**
- Produces: `load_config(path: &Path, env: &dyn EnvSource) -> Result<RawConfig, ConfigError>`.
- Produces: `resolve_config(raw: RawConfig, request: Selection, policy: &HostPolicy) -> Result<ResolvedConfig, ConfigError>`.
- Produces: `validate_static(&ResolvedConfig) -> Result<(), ConfigError>`, executor-independent `RuntimeProbe` и async `validate_runtime(&ResolvedConfig, &dyn RuntimeProbe, CancellationToken) -> Result<(), ConfigError>`.
- Produces: `SecretString` с redacted `Debug`/`Display`, `SeedLocator::{Host(PathBuf), Image(Utf8PathBuf)}`, `InfobaseSource::{Empty, File1Cd(SeedLocator), DumpDt(SeedLocator)}`, `ExecutorConfig::{Local, Docker}`, `PublishMode::{Disabled, DryRun, Live}`.

- [x] **Step 1: Написать тесты короткой/расширенной записи и секретов**

```rust
#[test]
fn resolves_short_steps_and_redacts_secrets() {
    let raw = load_fixture("server.yaml", &env([
        ("SERVER_PASSWORD_1C", "one-secret"),
        ("SERVER_PASSWORD_PG", "db-secret"),
    ])).unwrap();
    let cfg = resolve_config(raw, Selection::profile("server"), &policy()).unwrap();
    assert_eq!(cfg.pipeline("ci").steps[0].kind, StepKind::Prepare);
    assert!(!format!("{cfg:?}").contains("one-secret"));
}

#[test]
fn repository_mount_must_be_allowed_by_host_policy() {
    assert_matches!(resolve_fixture("host-mount.yaml", HostPolicy::deny_all()),
        Err(ConfigError::MountDenied { .. }));
}

#[test]
fn accepts_only_absolute_image_seed_for_docker() {
    assert_eq!(parse_seed("image:/opt/seeds/base.dt").unwrap().scope(), SeedScope::Image);
    assert!(parse_seed("image:relative/base.dt").is_err());
}

#[test]
fn rejects_live_publication_without_trusted_origin_and_pipeline() {
    assert_matches!(resolve_fixture("live-untrusted.yaml", policy()),
        Err(ConfigError::UntrustedPublication { .. }));
}
```

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test config`
Expected: FAIL, модуль `config` отсутствует.

- [x] **Step 3: Реализовать deserialize → interpolate → validate**

```rust
pub struct HostPolicy {
    pub allowed_env: BTreeSet<String>,
    pub mount_roots: Vec<PathBuf>,
    pub trusted_endpoint_origins: BTreeSet<Url>,
    pub trusted_pipeline: bool,
    pub approved_shared_lock_roots: BTreeSet<PathBuf>,
}

pub enum StepSpec {
    BuiltIn { step: StepKind, timeout: Option<Duration>, retry: u8 },
    Exec(ExecSpec),
}
```

`RawConfig` и `ResolvedConfig` полностью объявляются в этой задаче и содержат: `default_pipeline`; profiles; `ExecutorConfig` с env/mount requests; `InfobaseConfig::{File, Server}` с seed, DBMS, `cluster_auth`, тремя databases и `LockConfig`; `PrepareConfig { migration: MigrationConfig { close_epf, timeout, use_hw_licenses }, after: Vec<ExecSpec> }`; pipelines/steps; `AllureConfig` с service URL, project ID, request timeout, lock config и `#[serde(default)] publish_mode`; `GitFlicConfig` с API/project/token/timeouts и `#[serde(default)] publish_mode`; `TelegramConfig` с API/chat/token/timeouts и `#[serde(default)] publish_mode`. Default каждого `publish_mode` — `PublishMode::Disabled`. Последующие задачи эти immutable DTO только потребляют и не изменяют `src/config/model.rs`.

Resolve отклоняет `default_pipeline`, ссылающийся на отсутствующий pipeline. Интерполяция принимает только полную форму `${NAME}` и только если `NAME` административно разрешён в `HostPolicy.allowed_env`; она собирает значения секретных полей в `RedactionSet`, canonicalize-ит только `SeedLocator::Host`, валидирует абсолютный POSIX container path у `SeedLocator::Image` и отклоняет image locator для local executor. После пересечения `executor.env` с policy resolver читает только разрешённые значения и также добавляет их в `RedactionSet`. Origins Allure/GitFlic/Telegram должны принадлежать `trusted_endpoint_origins`; `PublishMode::Live` отклоняется без trusted pipeline или trusted origin. Shared `locks.root` обязан точно совпадать с attested `HostPolicy.approved_shared_lock_roots`; `locks.mode: local` остаётся явным single-host исключением. Остальные ошибки: server seed кроме `.dt`, retry не-test step, пересекающиеся Docker targets и незарегистрированные имена шагов.

`validate_static` проверяет schema, locator syntax/mapping, graph inputs, trusted origins и policy без процессов. Task 2 определяет только port `RuntimeProbe` для version, registered server Ref и image-scoped seed/EPF; его fake implementation покрывает contract tests. Executor-backed implementation появляется после Task 6 и сохраняет публичное поведение `validate_runtime`, вызываемого только `validate`/`run`: bounded ephemeral Docker context имеет unique label и гарантированный stop/kill cleanup.

- [x] **Step 4: Проверить fixtures и schema errors**

Run: `cargo test --test config`
Expected: PASS для file/server/image/integration fixtures и round-trip всех DTO; absent `publish_mode` даёт `Disabled`; missing env, denied mount, invalid retry, untrusted Live origin/pipeline, unapproved shared lock root и неизвестный `default_pipeline` дают конкретные `ConfigError`; static validation не вызывает `ProcessPort`, HTTP client или сеть.

- [x] **Step 5: Commit**

```bash
git add src/config tests/config.rs tests/fixtures/config
git commit -m "feat: load and validate v8-ci configuration"
```

### Task 3: Typed DAG и детерминированный planner

**Files:**
- Modify: `src/domain/mod.rs` (re-export `AppExitCode` from Task 1 with plan/state types)
- Create: `src/domain/step.rs`
- Create: `src/domain/plan.rs`
- Create: `src/planner.rs`
- Create: `tests/planner.rs`

**Interfaces:**
- Consumes: `ResolvedConfig`, `StepKind` из Task 2.
- Produces: `StepId`, `StepOrdinal`, `Dependency::{Artifact, AllSelectedTestsTerminal, PipelineTerminal}`, `Plan`, `Planner::build`; `exec` — явный typed `PlanNode` с ordinal, но без неявной dependency.

- [x] **Step 1: Зафиксировать граф CI тестом**

```rust
#[test]
fn plans_parallel_tests_and_terminal_report_fan_in() {
    let plan = Planner::build(ci_config()).unwrap();
    assert_eq!(plan.dependencies("yaxunit"), [Dependency::artifact("prepare")]);
    assert_eq!(plan.dependencies("va"), [Dependency::artifact("prepare")]);
    assert_eq!(plan.dependencies("report"), [Dependency::all_selected_tests_terminal()]);
    assert_eq!(plan.ready_after(["prepare"]), vec!["yaxunit", "va"]);
}
```

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test planner`
Expected: FAIL, `Planner` отсутствует.

- [x] **Step 3: Реализовать registry и graph validation**

```rust
pub struct PlanNode {
    pub id: StepId,
    pub ordinal: StepOrdinal,
    pub kind: StepKind,
    pub dependencies: Vec<Dependency>,
}
```

Статический registry содержит семь шагов спецификации и `exec`. Planner ничего не вставляет: `exec` становится самостоятельным узлом, получает порядок из внешнего списка, но зависит только от явно объявленных typed inputs. Он отклоняет duplicate identity, missing artifact producer, cycle, report без выбранных test steps и release без release artifact.

- [x] **Step 4: Проверить JSON plan и стабильный порядок**

Run: `cargo test --test planner`
Expected: PASS; повторное построение даёт byte-identical JSON и ready order `(ordinal, identity)`.

- [x] **Step 5: Commit**

```bash
git add src/domain src/planner.rs tests/planner.rs
git commit -m "feat: build deterministic typed pipeline plans"
```

### Task 4: Run state, artifact store и exit aggregation

**Files:**
- Create: `src/domain/state.rs`
- Create: `src/run_store.rs`
- Create: `tests/run_store.rs`

**Interfaces:**
- Produces: `StepState::{Pending, Ready, Running, Succeeded, TestFailed, InfraFailed, Cancelled, Skipped}`.
- Produces: `RunStore::create`, `write_plan`, `transition`, `publish_artifact`, `cleanup_infobases`, `finish`, `RunLease`.
- Produces: `aggregate_exit(cancelled: bool, states: &[StepState]) -> AppExitCode`.

- [x] **Step 1: Написать тест atomic publication и приоритетов**

```rust
#[test]
fn cancellation_wins_then_infra_then_tests() {
    assert_eq!(aggregate_exit(true, &[StepState::InfraFailed]), AppExitCode::Cancelled);
    assert_eq!(aggregate_exit(false, &[StepState::InfraFailed, StepState::TestFailed]), AppExitCode::Infra);
    assert_eq!(aggregate_exit(false, &[StepState::TestFailed]), AppExitCode::Test);
}

#[test]
fn failed_staging_never_replaces_prepared_artifact() { /* tempdir + injected rename failure */ }

#[test]
fn rewrites_existing_run_json_atomically() { /* записать три последовательных state version */ }

#[test]
fn successful_run_deletes_only_registered_database_payloads() { /* seed и logs остаются */ }

#[test]
fn second_run_reconciles_terminal_payloads_without_touching_active_run() { /* lock fixture */ }

#[test]
fn cleanup_failure_changes_success_to_infra_and_records_remaining_path() { /* denied delete */ }
```

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test run_store`
Expected: FAIL, state/store отсутствуют.

- [x] **Step 3: Реализовать run root и atomic sibling rename**

`RunStore` создаёт `build/v8-ci/<uuid>/`, пишет JSON через sibling `.tmp`, fsync-ит file и parent directory, где это поддержано, запрещает publication из path вне run root и сохраняет причины `Skipped`/`Cancelled`. Повторная запись использует POSIX atomic rename и Windows `ReplaceFileW` через малый target-specific helper, поэтому существующий `run.json` не удаляется отдельным шагом. Prepared artifact stage создаётся на том же filesystem, что target.

`RunStore::create` берёт `RunLease` и хранит его до terminal write и cleanup. При создании database payload store регистрирует его typed kind и canonical path. Finalizer после последнего consumer-а удаляет только зарегистрированные `staging/**/1Cv8.1CD`, `prepared/1Cv8.1CD`, `prepared/prepared.dt`, `steps/*/infobase` и `ibcmd-data` внутри текущего run root; seed, logs/results/diagnostics и весь parent root не являются допустимыми targets. После terminal success cleanup обязателен, а его ошибка заменяет exit `0` на `3`. При failure/cancel действует тот же cleanup, кроме явного `--keep-failed-infobase`. На старте reconciliation может cleanup-ить terminal run только после успешного nonblocking exclusive захвата его `RunLease`; active run не трогается.

- [x] **Step 4: Проверить store**

Run: `cargo test --test run_store`
Expected: PASS; в сериализованном `run.json` отсутствуют secrets, присутствует cleanup outcome, после success нет database payloads, seed неизменён, active run не затронут.

- [x] **Step 5: Commit**

```bash
git add src/domain/state.rs src/run_store.rs tests/run_store.rs
git commit -m "feat: persist atomic pipeline run state"
```

### Task 5: Единый cancellable process boundary

**Files:**
- Create: `src/process/mod.rs`
- Create: `src/process/port.rs`
- Create: `src/process/system.rs`
- Create: `tests/process.rs`

**Interfaces:**
- Produces: `ProcessRequest { executable, args, cwd, env, timeout, sensitivity }`.
- Produces: `ProcessOutput { status, stdout, stderr, duration }`.
- Produces object-safe `#[async_trait] ProcessPort: Send + Sync` с `async fn run(&self, request, CancellationToken) -> Result<ProcessOutput, ProcessError>`; consumers хранят `Arc<dyn ProcessPort>`.

- [x] **Step 1: Написать timeout/cancellation/redaction tests**

```rust
#[tokio::test]
async fn cancellation_terminates_owned_process_tree() {
    let token = CancellationToken::new();
    let running = tokio::spawn(system().run(spawning_child_request(), token.clone()));
    token.cancel();
    assert_matches!(running.await.unwrap(), Err(ProcessError::Cancelled));
    assert!(!owned_child_is_alive());
}

#[test]
fn redacts_secret_split_between_output_chunks() { /* fake child пишет две половины секрета */ }
```

Helper использует `std::env::current_exe()` и специальную env-переменную в начале test binary; отдельный неисполняемый файл под `tests/helpers` не создаётся.

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test process`
Expected: FAIL, `ProcessPort` отсутствует.

- [x] **Step 3: Реализовать argv-only spawn и bounded shutdown**

На POSIX создать process group и посылать TERM→KILL; на Windows использовать `process-wrap` Job Object с kill-on-close. `SensitiveProcess` запрещает печатать argv. stdout/stderr проходят chunk-boundary-safe streaming redaction до записи; full host environment не наследуется. Тестовые разрешённые `executor.env` проверяются на отсутствие значений в stdout, stderr, diagnostics и `run.json`.

- [x] **Step 4: Проверить обе ветви текущей ОС и fake port**

Run: `cargo test --test process`
Expected: PASS; timeout и cancellation не оставляют helper process.

- [x] **Step 5: Commit**

```bash
git add src/process tests/process.rs
git commit -m "feat: add cancellable process execution boundary"
```

### Task 6: Local/Docker executor contexts и RunnerIdentity

**Files:**
- Create: `src/executor/mod.rs`
- Create: `src/executor/local.rs`
- Create: `src/executor/docker.rs`
- Create: `tests/executor.rs`
- Create: `tests/docker_integration.rs`

**Interfaces:**
- Consumes: `ProcessPort`, `ExecutorConfig`, `HostPolicy`.
- Produces: `ExecutorContext::map_path`, `run`, `probe_runner` и executor-backed `RuntimeProbe`.
- Produces: минимальные `RunnerVersionEnvelope { name, version }` и `RunnerIdentity { executable: Option<PathBuf>, image_id: Option<String>, version: Version }`; строгая per-command compatibility остаётся Task 7.

- [x] **Step 1: Написать fake-Docker contract tests**

```rust
#[tokio::test]
async fn docker_probes_runner_inside_pinned_image() {
    let port = RecordingProcessPort::new([
        output("sha256:image"), output(r#"{"ok":true,"command":"version","duration_ms":1,"data":{"name":"v8-runner","version":"0.5.5"},"warnings":[],"steps":[],"error":null}"#),
    ]);
    let ctx = DockerExecutor::prepare(config(), policy(), &port).await.unwrap();
    assert_eq!(ctx.identity().image_id.as_deref(), Some("sha256:image"));
    assert_eq!(port.requests()[1].args[0..2], ["run", "--rm"]);
}


#[tokio::test]
async fn cancellation_stops_then_kills_named_container() { /* fake Docker CLI trace */ }
```

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test executor`
Expected: FAIL, executors отсутствуют.

- [x] **Step 3: Реализовать local и Docker CLI adapters**

Docker сначала выполняет `docker image inspect --format {{.Id}}`, затем во всех requests использует ID. `probe_runner` получает и проверяет минимальный JSON `RunnerVersionEnvelope`, создаёт `RunnerIdentity`; этот identity реализует объявленный в Task 2 runtime probe contract. Каждый container получает уникальные `--name v8-ci-<run>-<step>-<attempt>` и labels run/step. При cancel/timeout executor выполняет bounded `docker stop`, затем `docker kill`, проверяет `docker inspect`/label query и только потом сообщает terminal state. Project mount `ro`, run root `rw`; env/mount requests пересекаются с host policy. Windows host paths передаются Docker CLI отдельными argv без shell/MSYS. `SeedLocator::Image` не монтируется и передаётся как container path; host seed отображается через разрешённый read-only mount.

- [x] **Step 4: Проверить mapping и policy**

Run: `cargo test --test executor`
Expected: PASS для local, Windows→Linux mapping, host/image seeds, denied root, overlapping target, pinned-image probe и отсутствующего контейнера после cancel/timeout.

- [x] **Step 5: Проверить реальный Docker lifecycle без 1С**

`tests/docker_integration.rs` компилируется feature-ом `docker-integration`, использует заранее зафиксированный digest маленького image и проверяет реальные `ro` project/`rw` run mounts, allowlisted env, image ID, timeout/cancel и отсутствие containers с test label.

Run in Docker-capable CI: `cargo test --features docker-integration --test docker_integration -- --test-threads=1`
Expected: PASS; `docker ps -a --filter label=v8-ci.test=<id>` пуст.

- [x] **Step 6: Commit**

```bash
git add src/executor tests/executor.rs tests/docker_integration.rs
git commit -m "feat: execute pipeline work locally or in Docker"
```

### Task 7: v8-runner JSON contract и effective configuration

**Files:**
- Create: `src/runner/mod.rs`
- Create: `src/runner/envelope.rs`
- Create: `src/runner/compat.rs`
- Create: `src/runner/effective.rs`
- Create: `tests/runner_contract.rs`
- Create: `tests/fixtures/runner/`

**Interfaces:**
- Consumes: `ExecutorContext`, `ProcessPort`, `RunStore`.
- Produces: `RunnerClient::version`, `build`, `launch`, `test_yaxunit`, `test_va`, `make`.
- Produces: strict `classify(command, process_status, envelope, identity: &RunnerIdentity) -> Result<CommandOutcome, UnsupportedContract>`.
- Produces: `EffectiveConfigBuilder::for_step`.

- [x] **Step 1: Написать envelope matrix tests**

```rust
#[test]
fn launch_requires_successful_external_epf_wait() {
    for fixture in ["launch-missing-wait.json", "launch-exit-1.json", "launch-timeout.json"] {
        assert_matches!(classify_launch(load(fixture), success_status()),
            Err(UnsupportedContract::LaunchWait(_)));
    }
}
```

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test runner_contract`
Expected: FAIL, runner contract отсутствует.

- [x] **Step 3: Реализовать strict envelope и compatibility table**

Task 6 уже определил minimal version envelope и identity. Здесь первая compatibility entry принимает только точно проверенный `v8-runner 0.5.5` и расширяет identity исчерпывающей strict classification для каждой команды; новая версия добавляется вместе с отдельным contract fixture. Unknown version/enum и process/envelope disagreement дают `UnsupportedContract`. Команды строятся как `v8-runner --config <path> --json-message --no-color <command...>`.

- [x] **Step 4: Реализовать effective config mapping**

Загрузить primary + sibling local overlay с recursive merge-семантикой `v8-runner`, разрешить все path-bearing поля от primary directory, заменить connection, `infobase.dbms.name` на назначенную server database и `workPath` на step run root, затем сериализовать executor paths. Effective YAML создаётся owner-only (`0600` POSIX; user-only ACL Windows), регистрируется как private temporary resource, никогда не попадает в artifact walk и удаляется guard-ом после success/error/cancel. Добавить fixtures nested project, server rewrites, все `infobase.*`/`tools.*`/`tests.*` paths и Windows host→Linux container.

Каждый вызов `v8-runner` до классификации сохраняет после redaction четыре файла: `v8-runner.json` с raw envelope bytes, `stdout.log`, `stderr.log`, `result.json` с typed outcome. Даже malformed JSON сохраняется как raw diagnostics; `run.json` содержит SHA-256 опубликованных diagnostic files, но private effective YAML исключён.

- [x] **Step 5: Проверить полный contract suite**

Run: `cargo test --test runner_contract`
Expected: PASS для success/test-failure/infra/cancel/malformed/unknown, четырёх diagnostic files, owner-only effective config, cleanup после трёх terminal branches и всех path fixtures.

- [x] **Step 6: Commit**

```bash
git add src/runner tests/runner_contract.rs tests/fixtures/runner
git commit -m "feat: integrate the public v8-runner contract"
```

### Task 8: Scheduler с terminal fan-in и безопасным retry

**Files:**
- Create: `src/scheduler.rs`
- Create: `tests/scheduler.rs`

**Interfaces:**
- Consumes: `Plan`, `RunStore`, `CancellationToken` и implementation value `&dyn StepExecutor`.
- Produces: declaration cancellable `StepExecutor::execute(&PlanNode, CancellationToken) -> StepExecutionOutcome`, typed `StepExecutionOutcome::{Succeeded, TestFailed, InfraFailed, Cancelled, Skipped { cause }}` и `Scheduler::run(plan, executor: &dyn StepExecutor, max_parallel) -> RunSummary`.

- [x] **Step 1: Написать сценарии продолжения**

```rust
#[tokio::test]
async fn failed_yaxunit_does_not_block_va_and_report() {
    let summary = run_with([("yaxunit", TestFailed), ("va", Succeeded)]).await;
    assert_eq!(summary.start_order(), ["prepare", "yaxunit", "va", "report"]);
    assert_eq!(summary.exit_code(), AppExitCode::Test);
}

#[tokio::test]
async fn skipped_tests_satisfy_report_terminal_fan_in() { /* prepare infra-failed */ }
```

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test scheduler`
Expected: FAIL, scheduler отсутствует.

- [x] **Step 3: Реализовать stable ready queue**

Использовать ordered collection по `(StepOrdinal, StepId)`. Task 8 объявляет cancellable `StepExecutor` и его typed outcome, которые Task 9–12 реализуют для своих step kinds. Artifact dependency требует success; terminal dependency принимает все terminal states. Перед test retry executor выполняет owned-process/container quiescence guard; найденный `1cv8`, `1cv8c` или labelled container предыдущей попытки переводит step в `InfraFailed` без новой materialization. Только после чистого guard retry создаёт новую attempt identity и reset-копию ИБ; остальные step kinds retry отклонены config validator-ом.

- [x] **Step 4: Реализовать cancellation terminalization**

После token cancellation не запускать ready nodes, дождаться executor shutdown, атомарно записать states, затем release resources. Проверить `max_parallel: 2` только на fake steps, не включая это значение в пользовательский default.

- [x] **Step 5: Проверить scheduler**

Run: `cargo test --test scheduler`
Expected: PASS, включая partial results, deterministic order и fake orphan, блокирующий retry.

- [x] **Step 6: Commit**

```bash
git add src/scheduler.rs tests/scheduler.rs
git commit -m "feat: schedule typed pipeline steps"
```

### Task 9: File provider, BSP detection и v8.prepare

**Files:**
- Create: `src/infobase/mod.rs`
- Create: `src/infobase/file.rs`
- Create: `src/infobase/bsp.rs`
- Create: `src/infobase/designer.rs`
- Create: `src/steps/mod.rs`
- Create: `src/steps/prepare.rs`
- Create: `tests/file_prepare.rs`

**Interfaces:**
- Produces: `InfobaseProvider::stage`, `publish_prepared`, `materialize_for_test`.
- Produces: `detect_bsp(source_set: &SourceSet) -> Result<BspMode, PrepareError>`.
- Produces: provider-neutral `PreparedInfobase::{File, Server}` с resource lease, удерживаемым до terminal state; Task 9 реализует `File`.

- [x] **Step 1: Написать empty/1CD/DT/isolation tests**

```rust
#[tokio::test]
async fn prepares_once_and_clones_for_each_test() {
    let result = harness(FileSeed::OneCd("seed/1Cv8.1CD")).prepare().await.unwrap();
    let yax = result.materialize("yaxunit").unwrap();
    let va = result.materialize("va").unwrap();
    assert_ne!(yax.path(), va.path());
    mutate(&yax); assert!(!same_bytes(&yax, &va));
}

#[tokio::test]
async fn accepts_image_scoped_onecd_and_dt_without_host_canonicalization() { /* fake Docker port */ }

#[tokio::test]
async fn all_file_databases_are_created_below_current_run_root() { /* ни одной записи в seed/build/ib */ }
```

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test file_prepare`
Expected: FAIL, file provider отсутствует.

- [x] **Step 3: Реализовать staging и BSP detector**

`PrepareStep::execute` возвращает `PreparedInfobase::File` вместе с resource lease. Empty создаёт ИБ через runner init, `.1CD` копируется, `.dt` восстанавливается sensitive Designer adapter-ом. Любая staging/prepared/test ИБ получает путь только от `RunStore` внутри текущего `build/v8-ci/<run-id>`; provider не принимает произвольный writable target. Для `SeedLocator::Image` copy/restore выполняются внутри pinned container из абсолютного container path; local executor отклоняет этот locator. Detector проверяет фиксированный модуль в EDT/Designer path и отклоняет неоднозначный CONFIGURATION source set.

- [x] **Step 4: Реализовать migration gate**

`MigrationConfig.close_epf` — project/image locator с коротким default `tools/epf/ЗакрытьПредприятие.epf`; validation проверяет regular file в выбранном executor context. После build точный argv:

```text
v8-runner --config <effective> --json-message --no-color launch thin
  --wait-for-exit --wait-timeout-ms <bounded-ms>
  --c "ЗапуститьОбновлениеИнформационнойБазы;ЗавершитьРаботуСистемы;exitCodePath=<step>/result.exit"
  --execute <close-epf>
  --output <step>/platform.out.log
  --stderr-output <step>/platform.stderr.log
```

Для server profile adapter при необходимости добавляет отдельный `--raw-key /UseHwLicenses-`. Последовательность gate: проверить `external_epf_wait` → для BSP проверить marker `0` → `prepare.after` через общий `ExecSpec` → atomic publication. Ошибка любого барьера не публикует artifact. Тест сравнивает argv поэлементно и отдельно ломает wait outcome и BSP marker.

- [x] **Step 5: Проверить providers и failure injection**

Run: `cargo test --test file_prepare`
Expected: PASS для empty/1CD/DT, BSP/non-BSP, missing marker, exit 1, timeout, copy failure, независимых test copies, read-only seed и запрета writable path вне run root.

- [x] **Step 6: Commit**

```bash
git add src/infobase src/steps tests/file_prepare.rs
git commit -m "feat: prepare reusable file infobases"
```

### Task 10: YAxUnit и Vanessa Automation steps

**Files:**
- Create: `src/steps/test.rs`
- Create: `tests/test_steps.rs`

**Interfaces:**
- Consumes: `PreparedInfobase`, `EffectiveConfigBuilder`, `RunnerClient`.
- Produces: `TestStep::Yaxunit`, `TestStep::Vanessa`, `TestOutcome` и optional result artifacts.

- [x] **Step 1: Написать exact-command и classification tests**

```rust
#[tokio::test]
async fn tests_use_prepared_copy_without_rebuild() {
    let yax = run_step(StepKind::Yaxunit).await;
    assert_eq!(yax.runner_args(), ["test", "--no-build", "yaxunit", "--junit-output", yax.junit(), "all"]);
    let va = run_step(StepKind::Vanessa).await;
    assert_eq!(va.runner_args(), ["test", "--no-build", "va"]);
}
```

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test test_steps`
Expected: FAIL, test step отсутствует.

- [x] **Step 3: Реализовать оба steps и attempt directories**

Каждая попытка получает новую materialized ИБ и `steps/<id>/attempt-N`. Подтверждённый `test_failures` создаёт `TestFailed`, а spawn/timeout/malformed results — `InfraFailed`. YAxUnit сохраняет JUnit. VA создаёт private-копию VAParams, принудительно направляет оба Allure output в `private/build/out/allure/bdd`, копирует оттуда только обычные top-level files через RunStore и удаляет private output после успешной публикации.

- [x] **Step 4: Проверить retry и частичные artifacts**

Run: `cargo test --test test_steps`
Expected: PASS для success, test failure, infra failure, retry success и результатов при ненулевом test outcome.

- [x] **Step 5: Commit**

```bash
git add src/steps/test.rs tests/test_steps.rs
git commit -m "feat: run YAxUnit and Vanessa on prepared copies"
```

### Task 11: Server provider, locks и quiescence

**Files:**
- Create: `src/infobase/lock.rs`
- Create: `src/infobase/server.rs`
- Modify: `src/steps/prepare.rs`
- Modify: `src/steps/test.rs`
- Create: `tests/server_provider.rs`

**Interfaces:**
- Consumes: sensitive Designer/RAC process adapters, `RunStore`, three assigned database names.
- Produces: `ServerProvider::validate`, `restore_prepare`, `snapshot_prepared`, `restore_consumer`; modifies prepare/test wiring to implement `PreparedInfobase::Server` and retain its resource lease to terminal state.
- Produces: `DatabaseLockKey::new(cluster_endpoint, database)`.

- [x] **Step 1: Написать lifecycle contract test**

```rust
#[tokio::test]
async fn server_prepare_is_locked_quiesced_and_dumped() {
    let trace = harness().prepare_server().await.unwrap().trace;
    assert_eq!(trace, ["lock", "probe-ref", "deny-sessions", "terminate", "restore",
        "allow-sessions", "build", "migrate", "deny-sessions", "terminate", "dump",
        "allow-sessions", "unlock"]);
}

#[tokio::test]
async fn common_step_executor_runs_prepared_server_infobase() {
    let outcome = harness().scheduler_with_server().run_test("yaxunit").await;
    assert_matches!(outcome, StepExecutionOutcome::Succeeded);
}
```

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test server_provider`
Expected: FAIL, server provider отсутствует.

- [x] **Step 3: Реализовать lock и prerequisites**

`fs2` exclusive lock хранит owner JSON `{run_id, host, pid, timestamp}`; key включает нормализованный cluster endpoint и Ref. Durable dirty marker записывается atomically под shared `locks.root` при удержании того же database lock и читается/очищается только под ним. Межхостовый режим требует filesystem/environment с проверенной exclusive-lock semantics; validation документирует и проверяет этот precondition, не пытаясь угадать число hosts. `locks.mode: local` использует run-host root, явно single-host и маркируется в diagnostics.

- [x] **Step 4: Реализовать restore/dump lifecycle**

Под lock: запрет новых сеансов → terminate/verify → Designer `/RestoreIB` → снять запрет → build/migrate → снова запрет/terminate/verify → `/DumpIB` → снять запрет. При ошибке база получает durable dirty marker; consumer restore atomically очищает его только после полного success и держит database/resource lease до terminal test state.

- [x] **Step 5: Проверить failure/cancellation branches**

Run: `cargo test --test server_provider`
Expected: PASS для protected/unprotected cluster, missing Ref, collision, timeout, stale sessions, failed restore, pre-dump activity, common `StepExecutor` with `PreparedInfobase::Server` и cancellation cleanup.

- [x] **Step 6: Commit**

```bash
git add src/infobase/lock.rs src/infobase/server.rs src/steps/prepare.rs src/steps/test.rs tests/server_provider.rs
git commit -m "feat: prepare and isolate assigned server infobases"
```

Runtime acceptance follow-up (2026-08-25):

- [x] Заменён тестовый RAC façade на native CLI: discovery cluster/infobase UUID,
  `infobase update`, `session list/terminate`.
- [x] Добавлен optional `ras_port`, default `1545`; host берётся из `server`.
- [x] Live read-only `validate --profile server` нашёл три выделенных Ref.
- [x] Ошибки внешних server-команд сохраняют redacted stdout/stderr; доказана причина
  текущего restore failure: старый `_dt` image не имеет headless entrypoint и падает на GTK.
- [x] Пересобрать DT-тег с `ServerMode1C=true`, повторить destructive server pipeline,
  проверить тестовые результаты, dirty markers и cleanup.

### Task 12: exec, CF и provider integrations

Публичная scope этой задачи сохраняется, но реализация идёт внутренними TDD slices в данном порядке: `exec`/CF, report, release, notify/metrics. Каждая slice получает RED → minimal implementation → focused test до следующей.

**Files:**
- Create: `src/steps/exec.rs`
- Create: `src/steps/make_cf.rs`
- Create: `src/integrations/mod.rs`
- Create: `src/integrations/allure.rs`
- Create: `src/integrations/gitflic.rs`
- Create: `src/integrations/telegram.rs`
- Create: `src/steps/publish.rs`
- Create: `src/metrics.rs`
- Create: `tests/release_and_integrations.rs`

**Interfaces:**
- Produces: `ExecStep`, `MakeCfStep`, `PublishStep::{Report, Release, Notify}`.
- Produces async `ReportPublisher`, `ReleasePublisher`, `Notifier`, каждый метод которых принимает `CancellationToken`, absolute deadline и `PublishMode`.
- Produces typed outcomes `CfArtifact`, `ReportPublication`, `ReleasePublication`, `NotificationOutcome`.

- [x] **Step 1: Написать security/matrix/idempotency tests**

```rust
#[tokio::test]
async fn ibcmd_builder_uses_build_then_config_save() {
    let trace = harness(ProjectMatrix::EdtIbcmd).make_cf().await.unwrap().trace;
    assert_eq!(trace, ["v8-runner build", "ibcmd infobase config save"]);
}

#[tokio::test]
async fn ambiguous_post_is_not_retried() { /* server accepts body then closes */ }

#[tokio::test]
async fn disabled_and_dry_run_send_no_http_and_dry_run_records_evidence() { /* recording server */ }

#[tokio::test]
async fn cancellation_aborts_hanging_http_request() { /* fake server не завершает response */ }
```

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test release_and_integrations`
Expected: FAIL, steps/adapters отсутствуют.

- [x] **Step 3: Реализовать exec и CF matrix**

`ExecStep` запускает canonical executable внутри project root без shell и только с policy env. `DESIGNER/DESIGNER` вызывает runner make; `*/IBCMD` вызывает runner build, затем sensitive argv `ibcmd infobase config save <absolute-cf-artifact-path>`; тест сравнивает все argv поэлементно. Иная комбинация отклоняется до запуска.

- [x] **Step 4: Реализовать три минимальных adapters**

Один bounded reqwest client задаёт connect timeout и request deadline; каждый await обёрнут `tokio::select!` с общим cancellation token. Adapter принимает только trusted endpoint origin из Task 2. Allure валидирует YAxUnit/VA result filenames, объединяет partial results и под общим `CrossProcessLock` с key по нормализованному project ID выполняет всю последовательность `clean-results → send-results → generate-report`. GitFlic повторяет существующий GET/reconcile contract по tag/release/artifact: upload POST после потерянного ответа не повторяется в том же запуске, а следующий запуск сначала сверяет удалённое состояние. Telegram отправляет best-effort summary и bounded diagnostics archive. `Disabled` не выполняет remote action; `DryRun` записывает intended action/evidence без сети; `Live` разрешён только trusted `HostPolicy`. `PublishStep` преобразует terminal fan-in/artifacts в вызов выбранного adapter-а; обязательные report/release failures дают `InfraFailed`, notification сохраняет `NotificationOutcome` и по умолчанию не меняет exit code. `metrics.rs` формирует JSON из уже сохранённых duration/state без отдельной БД.

- [x] **Step 5: Проверить adapters fake HTTP server-ом**

Run: `cargo test --test release_and_integrations`
Expected: PASS для partial report, duplicate filename, двух concurrent Allure publishers, GitFlic GET/reconcile и ambiguous POST, Telegram `ok=false`, HTTP cancellation/deadline, oversized attachment, redaction, zero HTTP requests for `Disabled`/`DryRun` и persisted DryRun intended-action evidence.

- [x] **Step 6: Commit**

```bash
git add src/steps src/integrations tests/release_and_integrations.rs
git commit -m "feat: publish CF releases reports and notifications"
```

### Task 13: End-to-end CLI, SPPR migration contour и release pipeline

**Files:**
- Modify: `src/lib.rs`
- Modify: `src/main.rs`
- Modify: `src/cli.rs`
- Create: `tests/e2e_cli.rs`
- Create: `tests/live_file_acceptance.rs`
- Create: `tests/fixtures/fake-v8-runner.rs`
- Create: `v8ci.example.yaml`
- Create: `.gitflic-ci.yml`
- Create: `README.md`
- Opt-in external action only: modify `F:/1C/Projects/RT_VT/sppr_gitflic/v8ci.yaml`.
- Opt-in external action only after equivalence: SPPR GitFlic entrypoints and replaced `tools/ci` files.

**Interfaces:**
- Consumes: все предыдущие modules.
- Produces: сначала рабочие `validate`, `plan`, `run`, portable release artifacts и fake/file acceptance deliverables; затем, только по explicit user authorization, server acceptance и SPPR migration evidence.

- [x] **Step 1: Написать black-box E2E tests**

```rust
#[test]
fn cli_runs_partial_failure_pipeline_to_exit_one() {
    let fixture = fixture().fake_runner("yaxunit-test-failed-va-passed");
    fixture
        .command(["run", "ci"])
        .assert().code(1);
    assert_json(fixture.single_created_run_root().join("run.json"), |run| {
        run.step("yaxunit").is_test_failed() && run.step("va").is_succeeded()
    });
}

#[test]
fn run_without_name_uses_only_existing_default_pipeline() {
    fixture().without_config().command(["run"]).assert().code(2);
    fixture().config_without_default().command(["run"]).assert().code(2);
    fixture().config_with_default("ci").command(["run"]).assert().success();
}

#[test]
fn plan_never_starts_external_processes() {
    let fixture = fixture().with_path_sentinel_executables();
    fixture.command(["plan", "ci"]).assert().success();
    assert!(!fixture.sentinel_request_log().exists());
}

#[test]
fn successful_file_pipeline_removes_payloads_but_keeps_results() {
    let fixture = fixture().successful_file_pipeline();
    fixture.command(["run", "ci"]).assert().success();
    let root = fixture.single_created_run_root();
    assert!(root.join("run.json").is_file());
    assert!(root.join("results").is_dir());
    assert!(find_database_payloads(&root).is_empty());
    assert_eq!(fixture.seed_hash_before(), fixture.seed_hash_after());
}
```

Black-box fixture подставляет через `PATH` исполняемые sentinel scripts/binaries, которые пишут argv в temp file; in-memory trait object между test process и `cargo_bin` не используется.

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test e2e_cli`
Expected: FAIL, CLI ещё не связывает runtime modules.

- [x] **Step 3: Связать validate/plan/run**

До любого preflight CLI создаёт `CancellationToken` и устанавливает OS signal guard: Ctrl-C на всех платформах, SIGTERM на Unix; token передаётся runtime validation, Docker/RAC/runner/process и HTTP adapters. `validate`: config + host policy + executor RunnerIdentity + server prerequisites без mutations. `plan`: только статические load/resolve/validation + JSON/text DAG, без запуска `v8-runner`, Docker, RAC или иных процессов. `run`: cancellable runtime preflight, затем run store + scheduler + final exit aggregation. Optional CLI pipeline разрешается через `default_pipeline` только после проверки его существования.

Добавить subprocess tests: Unix посылает SIGTERM зависшему sentinel preflight; Windows вызывает общий cancel path, которым пользуется Ctrl-C handler. Оба ожидают exit `130`, terminal `run.json` при уже созданном run root и отсутствие owned processes/containers.

- [x] **Step 4: Добавить проектную и release документацию**

README содержит установку portable binary, короткие file/server примеры, host policy, exit codes и диагностику. GitFlic matrix собирает Windows x86_64, Linux GNU/musl и публикует SHA-256; версии зависимостей фиксируются `Cargo.lock`.

- [x] **Step 5: Выполнить fake E2E и полный quality gate**

Run: `cargo test --all-targets`

Run: `cargo fmt --check`

Run: `cargo clippy --all-targets -- -D warnings`

Expected: каждая команда завершается успешно, contract tests не ignored.

- [x] **Step 6: Добавить opt-in live Docker harness для настоящей 1С**

`tests/live_file_acceptance.rs` под feature `live-1c` читает четыре обязательные env-переменные, создаёт временные `v8ci.yaml`/host policy, но использует исходные проекты read-only. Seed монтируется отдельным read-only file mount. Acceptance effective config задаёт `infobase.user: Admin` и не сериализует `infobase.password`. Harness до/после считает SHA-256 seed, получает run ID из JSON output, проверяет пути всех effective connections, отсутствие labelled containers и отсутствие `1Cv8.1CD`/`.dt`/`ibcmd-data` после cleanup.

```rust
#[test]
fn edt_prepare_and_full_ci_cleanup_twice() { /* два run ID, один seed hash, ноль payloads */ }

#[test]
fn designer_prepare_uses_same_seed_copy_and_cleans_it() { /* format DESIGNER */ }
```

- [x] **Step 7: External gate — проверить локальный Docker и execution image**

Run (PowerShell):

```powershell
docker version
docker run --rm registry.gitflic.ru/project/rt-vt/onec-images/sppr-ci:8.5.1.1423_2026.1.2 `
  bash -lc 'v8-runner --version && test -x /opt/1cv8/current/ibcmd && test -x /opt/1cv8/current/rac && (test -x /opt/1cv8/current/1cv8 || test -x /opt/1cv8/current/1cv8c) && /opt/1C/1CE/components/1cedt/1cedtcli --help'
```

Expected: Docker client/server доступны; `v8-runner 0.5.5`, `ibcmd`, `rac`, клиент 1С и EDT CLI
с рабочим JRE/JDK существуют. После пересборки 2026-08-24 все условия выполнены: EDT использует
OpenJDK 17 из `/opt/1C/1CE/components`, `1cedtcli --help` успешно запускается.

- [x] **Step 8: External gate — запустить live EDT acceptance на эталонной базе**

```powershell
$env:V8_CI_ACCEPTANCE_EDT_PROJECT='F:\1C\Projects\RT_VT\sppr_gitflic'
$env:V8_CI_ACCEPTANCE_XML_PROJECT='F:\1C\Projects\RT_VT\sppr_xml'
$env:V8_CI_ACCEPTANCE_SEED='F:\1C\Projects\v8-ci\build\ib\1Cv8.1CD'
$env:V8_CI_ACCEPTANCE_IMAGE='registry.gitflic.ru/project/rt-vt/onec-images/sppr-ci:8.5.1.1423_2026.1.2'
cargo test --features live-1c --test live_file_acceptance edt_prepare_and_full_ci_cleanup_twice -- --nocapture --test-threads=1
```

Expected: оба запуска используют `Admin` без пароля и имеют разные run ID; build/migration выполняются по одному разу на запуск; YAxUnit и VA получают разные базы; seed SHA-256 не меняется; завершённые run roots не содержат database payloads.

После пересборки image `v8.prepare` полностью выполнил EDT export, загрузку основной конфигурации,
export YAxUnit и загрузку расширения. Vanessa фактически выполнила 111/111 сценариев без ошибок.
Один полный run завершился инфраструктурно из-за двух совместимых с `v8-runner 0.5.5` деталей:
старый envelope не содержит необязательный `execution.errors`, а JUnit первоначально выгружался
в управляемый каталог `steps/` и удалялся следующей атомарной публикацией RunStore как
незарегистрированный файл. Парсер теперь принимает отсутствующее поле; JUnit выгружается во
временный `scratch/test-junit/<uuid>` вне служебного staging RunStore. RunnerClient сохраняет его
байты до атомарной публикации диагностик и восстанавливает после неё; test-step копирует файл в
разрешённый publication staging, публикует через RunStore и очищает scratch. После исправлений
два полных run повторены; cleanup/SHA-инварианты подтверждены ниже.

Первый run после исправления JUnit завершился успешно. Во втором prepare и YAxUnit прошли, но
Vanessa после выполнения сценариев зависла на закрытии последнего TESTCLIENT до часового timeout.
Live harness использует штатный безопасный retry только для VA (`timeout: 20m`, `retry: 1`): новая
попытка получает отдельную копию базы и стартует лишь после quiescence предыдущей.

Финальный двойной запуск 2026-08-24 завершился успешно за 3862.73 с. Harness подтвердил разные
run ID, неизменные SHA-256 seed и EDT tree, `Admin` без password, изолированные базы тестов,
отсутствие database payloads в завершённых run roots и отсутствие owned containers после cleanup.

- [x] **Step 9: Запустить Designer compatibility acceptance**

```powershell
cargo test --features live-1c --test live_file_acceptance designer_prepare_uses_same_seed_copy_and_cleans_it -- --nocapture --test-threads=1
```

Expected: `sppr_xml` остаётся неизменным, build/migration выполняются на копии seed внутри нового run root, после успеха копия удалена. Если XML-исходники устарели относительно EDT, их актуализация оформляется отдельной утверждённой задачей, а не скрытым действием теста.

Harness копирует XML tree во временный каталог, добавляет туда VA EPF, VAParams и features из
EDT-проекта и запускает только `v8.prepare`. Disposable `designer-project/src` монтируется rw,
поскольку Designer обновляет `ConfigDumpInfo.xml`; остальной проект и оригинальные XML/EDT trees,
а также seed остаются read-only.

Финальный Designer acceptance 2026-08-24 завершился успешно за 570.86 с. Проверены неизменность
оригинального XML tree и seed SHA-256, `Admin` без password, отсутствие database payloads и owned
containers после cleanup.

- [x] **Step 10: Opt-in external gate — создать SPPR `v8ci.yaml`, не удаляя старый CI**

До действия проверить чистое дерево обоих checkout-ов, получить явную авторизацию пользователя, зафиксировать migration evidence и rollback notes. Только затем разрешено изменить внешний SPPR checkout: file profile повторяет текущие image/license inputs; server profile перечисляет `sppr_ci_prepare`, `sppr_ci_yaxunit`, `sppr_ci_va`. Запустить старый и новый pipeline на одном commit и сохранить в migration evidence: outcomes, exit codes, JUnit/Allure, prepared hash, CF hash, diagnostics и dry-run публикаций. Без этих gate никаких изменений/удалений в `F:/1C/Projects/RT_VT/sppr_gitflic` не выполняется.

2026-08-25: параллельный config и rollback/evidence добавлены, old/new file tests и release
выполнены на SPPR commit `94d14f56`. VA совпал 111/111; YAxUnit не имеет падений, два
дополнительных skip нового контура объяснены изоляцией workPath. Бинарные CF имеют разные SHA,
но экспорт обеих CF дал одинаковые 11 985 прикладных файлов; различается только служебный
`ConfigDumpInfo.xml` с пересозданными `configVersion`. Step остаётся открытым: старый wrapper
теперь сохраняет prepared hash в diagnostics artifacts, но два чистых job (`1268`, `1273`)
завершились одной внутренней ошибкой GitFlic runner на разных шагах; фактический hash нельзя
получить до исправления Shell-agent. HTTP Allure и отсутствующая GitFlic dry-run конфигурация пока не дают
полный dry-run publication evidence. Повторный live release после исправления регистрации
`ibcmd-data` подтвердил полный cleanup. Подробности — во внешнем
`doc/specs/21_v8_ci_migration_evidence.md`.

Уточнение диагностики 2026-08-25: jobs `1268` и `1273` были прерваны командой
`interruptJob`. Ошибка `ExecutorCommandContextModel...ThreadLocal.get() is null` возникла
в финализации GitFlic Shell-agent 4.13 после прерывания и не является ошибкой YAxUnit,
Vanessa или JRE в execution image. Прерванный VA job оставил контейнер `bold_pasteur`;
он остановлен вручную, image `sppr-ci:8.5.1.1423_2026.1.2` не удалялся. В результате
на тот момент доказательства успешного штатного завершения и публикации ещё не были получены.

Pipeline 307 (ветка `feature/21_component_ci`, commit `6cd8247066967533827af6d9980157fa67cb04c6`):
job 1277 `test yaxunit` штатно завершён со статусом `SUCCESS`, exit code `0`.
Из артефакта получен prepared-infobase hash
`9ddf5c46124bb1c15536b430a59505fd9430db7256a7cd82651669037d7a76e3`;
JUnit: 144 tests, 0 failures, 0 errors, 2 skipped. Job 1278 Vanessa на момент записи выполняется.

Позднее pipeline 307 штатно завершён полностью: job 1278 `test vanessa automation` —
`SUCCESS`, exit code `0`, JUnit `111` tests / `0` failures / `0` errors / `0` skipped,
prepared-infobase hash
`dbe0bb42bb8325027bcd2c01abf03e0226801d27a942420b9481d11a65780567`.
Job 1279 `allure generate` — `SUCCESS`; publication status `success`, generator exit code `0`,
Allure publication duration 10 seconds. На сервере после завершения не осталось job-контейнеров;
образ `sppr-ci:8.5.1.1423_2026.1.2` сохранён.

**Сделано:** конфигурация `v8ci.yaml`, rollback notes, hash/diagnostics evidence,
локальные проверки и сравнение old/new file contour.

Новый публичный контур дополнительно проверен локальным evidence-run
`bf2607ae-826b-4d33-b35b-365ad1417708` на том же прикладном tree, что pipeline 307:
между `6cd82470` и текущим SPPR HEAD изменён только migration evidence, а `src`,
`v8project.yaml` и `v8ci.yaml` совпадают. `v8.prepare` завершён за 748 887 мс;
prepared SHA-256 — `cdb04f94dc9ec96fb0565bd814a76eb20cd3ac2c050e81af39e0dd1de86c46a8`.
YAxUnit: 144 tests, 0 failures, 0 errors, 4 skipped. `report.publish` в режиме
`dry-run` завершён за 25 мс и сохранил `allure-dry-run.json`; typed result имеет outcome
`dry-run`, сетевой запрос не выполнялся. Terminal cleanup удалил 1 086 795 405 байт,
`remaining=[]`; run-контейнеров не осталось, execution image сохранён.

CF evidence остаётся применимым к этому tree: между commit `94d14f56`, где старый и новый
CF сравнивались на уровне 11 985 прикладных файлов, и текущим HEAD нет изменений в `src`
или `v8project.yaml`. Step 10 закрыт. Server gate Step 11 позднее закрыт ниже. **Осталось:**
возможное переключение SPPR entrypoints Step 12. До отдельной авторизации старый SPPR CI не
удалять и entrypoints не заменять.

- [x] **Step 11: Opt-in external gate — провести ручную server-проверку публичных команд**

Перед live-run 2026-08-25 code audit обнаружил две ошибки adapter: Designer-вызовы теряли
application credentials, а RAC использовал несуществующий façade вместо native CLI. TDD E2E
сначала воспроизвёл обе ошибки. Исправленный runtime передаёт credentials в Designer, умеет
повторить restore без них для новой базы без пользователей, получает cluster/infobase UUID
через native RAC и маскирует stdout/stderr внешних команд. Targeted server/E2E suites, полные
`fmt`, `clippy -D warnings` и tests по всем targets/features прошли.

Live `validate --profile server` с DT-образом успешно нашёл три Ref. Авторизованный `run`
дошёл до session barrier и Designer, после чего доказал внешний blocker: локальный `_dt` image
создан 2026-08-04 без headless entrypoint и обе попытки `/RestoreIB` завершаются сообщением
`Unable to initialize GTK+`. Обычный тег от 2026-08-24 уже содержит headless entrypoint;
нужно пересобрать именно `_dt` с `ServerMode1C=true`, затем повторить acceptance.

После пересборки исправлены обнаруженные live-контракты: Docker Designer использует Linux argv
`DESIGNER` и `/Out /dev/stderr`; session barrier передаёт один permission code в RAC и `/UC`;
effective config заменяет полный DBMS contract каждой назначенной базы; server Vanessa получает
`/UseHwLicenses-` для TestManager и через private-копию VAParams для дочерних TestClient.
Исходный VAParams остался неизменным.

Финальный run `61dba187-13fa-4c8e-bb12-b599d2c3994d` 2026-08-26 завершился `success` за
1 711 120 мс. Prepare выполнен один раз за 815 332 мс; YAxUnit — 144 tests, 0 failures,
0 errors, 4 skipped; Vanessa — 111 passed, 0 failed/errors/skipped. Три назначенных Ref прошли
restore/dump/quiescence под locks. Cleanup удалил prepared DT (105 257 883 bytes),
`remaining=[]`; owned containers отсутствуют. Execution image сохранён с ожидаемым image ID.

Предыдущий run `da434f2c-4fd1-46cb-aeeb-bf44c9d1256c` был жёстко прерван контроллером после
выполнения VA и потому намеренно остался lifecycle `running`; его единственный orphan payload
`prepared/prepared.dt` не удалён, поскольку локальная tool policy дважды заблокировала точный
`Remove-Item` до выполнения. Контейнеров этого run нет, server `sessions-deny=off`, image сохранён.

Run: `v8-ci validate`

Run: `v8-ci plan ci`

Run: `v8-ci run ci`
Expected: prepare выполняется один раз; YAxUnit и VA используют независимые копии; итог совпадает со старым file pipeline.

Run: `v8-ci validate --profile server`

Run: `v8-ci run --profile server ci`
Expected: три Ref проверены, restore/dump/quiescence проходят под locks, тесты используют закреплённые базы.

- [x] **Step 12: Opt-in external gate — переключить SPPR entrypoints только после сравнения**

Только после clean-tree checks, successful server acceptance, migration evidence, rollback notes и отдельной explicit user authorization заменить команды GitFlic на получение `v8-ci` + `v8-ci run ci`; удалить только scripts/tests, чьи функции покрыты migration matrix. Эти mutations не являются автоматическим продолжением Task 13. Оставить административную очистку runner и удалённый PowerShell SSH wrapper, как требует спецификация.

Перед переключением закрыта обнаруженная на server evidence-run доработка VA Allure: production composition больше не передаёт `allure_directory: None`; file/server VA используют неизменяемый проектный VAParams только как источник для private-копии, оба Allure-каталога фиксируются внутри текущей попытки, top-level файлы регистрируются в `run.json` и поступают в `report.publish`, затем private output удаляется. Публичный E2E проверяет совместную передачу JUnit + VA result и отсутствие private-каталога. После изменения обязателен отдельный `sol high` review/fix до mutations SPPR entrypoints.

Scoped `sol high` review 2026-08-26 выполнен. Исправлены оба важных замечания: Windows reparse attribute теперь отклоняется явно, а полный набор путей и UTF-8 имён валидируется до первой публикации, поэтому unsafe entry не оставляет частичный artifact journal. Также уточнена typed-диагностика неверной формы VAParams. Windows reparse regression прошёл mutation-check; Unix non-UTF-8 regression добавлен под `cfg(unix)`.

- [ ] **Step 13: Провести приёмочное тестирование после переключения SPPR на GitFlic**

Этот gate выполняется именно на уже переключённых GitFlic entrypoints, а не локальным запуском и не старым wrapper. Один pipeline на актуальном commit обязан пройти всю последовательность `test_ci → test v8-ci → allure generate`. Проверить и сохранить в migration evidence:

- portable `v8-ci` скачан из закреплённого private GitHub release, SHA-256 совпал, `validate` и `plan ci` успешны;
- `run ci` использовал настроенный file/server profile и завершил prepare, YAxUnit и Vanessa Automation без infrastructure failure;
- `run.json` имеет terminal states и зарегистрированные artifacts; exporter передал в `build/allure-input` результаты YAxUnit и VA, diagnostics и job metrics;
- job `allure generate` принял новый bundle и сформировал отчёт; статусы тестов и число результатов сопоставлены с migration evidence;
- после job отсутствуют owned run-контейнеры и database payloads; выделенные server-базы остаются пригодны для следующего запуска; execution image не удаляется;
- скачаны и проверены GitFlic artifacts, записаны pipeline/job IDs, commit, release version и выявленные/исправленные причины сбоев.

При любом `WARNING`/`FAILED` Step остаётся открытым даже при `allow_failure: true`. После исправления запускать новый pipeline на новом commit; старый не считать доказательством. Rollback entrypoints сохранять до успешного закрытия этого gate.

Текущий acceptance-run: GitFlic pipeline `#314`, SPPR commit `b9257d47`, portable release `v0.1.1-step12`; результат и проверка artifacts ещё не зафиксированы.

- [x] **Step 14: Commit v8-ci; SPPR commit — только opt-in external gate**

```bash
# v8-ci
git add src tests README.md v8ci.example.yaml .gitflic-ci.yml Cargo.lock
git commit -m "feat: deliver the v8-ci MVP"

# SPPR только после clean-tree checks, server/migration evidence, rollback notes и explicit user authorization
git add v8ci.yaml gitflic-ci_linux.yaml gitflic-ci_windows.yaml tools/ci
git commit -m "ci: migrate SPPR pipelines to v8-ci"
```

## Review evidence

- [x] Архитектура описана отдельно в `docs/architecture.md` и прошла два раунда review/fix: round 1 — `9e522b8`; round 2 и его scoped residual fixes — `1639943`, `141a6c0`, `1021fc9`.
- [x] Финальный review/fix round 1 завершён в `682be31`.
- [x] Финальный review/fix round 2 завершён в `5fec961`, `5d3507a`, `dfc0625`, `11eb800`; итоговая scoped-перепроверка вернула `CLEAN`.
- [x] Третий финальный раунд отменён явным решением пользователя 2026-08-23 для экономии времени и токенов.
- [x] README, configuration guide, operations guide и архитектурный обзор синхронизированы с итоговыми runtime-контрактами.

## Final Verification

### Обязательные проверки v8-ci

- [x] `cargo test --locked --all-targets --all-features` — все unit/contract/E2E tests проходят.
- [x] `cargo fmt --all -- --check` — форматирование чистое.
- [x] `cargo clippy --locked --all-targets --all-features -- -D warnings` — предупреждений нет.
- [ ] `cargo audit` — локально команда отсутствует; release CI/tooling использует заранее закреплённый `cargo-audit 0.21.2`, без ad-hoc установки в host environment.
- [x] `v8-ci validate`, `plan ci` и fake/file `run ci` прошли; `Disabled`/`DryRun` integrations не сделали HTTP request и сохранили evidence.
- [x] Два последовательных live file run используют разные `<run-id>`, создают базы только под `build/v8-ci/<run-id>` и после успеха не оставляют `1Cv8.1CD`, `.dt` или `ibcmd-data`.
- [x] SHA-256 `F:\1C\Projects\v8-ci\build\ib\1Cv8.1CD` до и после EDT/Designer acceptance совпадает; effective configs содержат `Admin` и не содержат password.
- [x] Designer `v8.prepare` прошёл на `F:\1C\Projects\RT_VT\sppr_xml` без изменения его исходников.
- [x] В артефактах и логах отсутствуют значения всех test secrets из `RedactionSet`.
- [x] Windows, Linux GNU и Linux musl release archives запускают `v8-ci --help`; SHA-256 проверены локально 2026-08-24 на Rust 1.88.

### Только отдельно авторизованные server/SPPR migration checks

- [x] После clean-tree checks, server evidence, rollback notes и explicit user authorization выполнены server `validate --profile server`/`run --profile server ci`; restore остаётся opt-in external action.
- [x] После документированной эквивалентности и отдельной explicit user authorization изменены SPPR entrypoints; покрытые функции переключены на v8-ci, rollback-функции сохранены.
- [ ] После переключения актуальный GitFlic pipeline прошёл `test_ci → test v8-ci → allure generate`; его jobs, Allure bundle, diagnostics, metrics, cleanup и повторная пригодность server-баз проверены по Step 13.
