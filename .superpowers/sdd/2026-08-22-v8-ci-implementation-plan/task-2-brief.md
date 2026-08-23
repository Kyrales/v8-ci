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
