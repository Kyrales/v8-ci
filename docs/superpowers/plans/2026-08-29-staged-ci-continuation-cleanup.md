# Staged CI Continuation and Cleanup Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Реализовать нейтральное к CI поэтапное выполнение одного `v8-ci` run через GitFlic jobs с prepared-базой, ограниченным handoff, API-only release, Telegram-уведомлением и гарантированной cleanup-стадией.

**Architecture:** Первая команда `run` сохраняет неизменяемый canonical config snapshot и полный plan в административном managed state, выполняет YAML-prefix до checkpoint и экспортирует одноразовый handoff. `continue` проверяет identity, поколение, nonce, trusted binary и локальный RunStore на том же физическом runner, гидратирует только нужные секреты/capabilities и исполняет следующий prefix. CI YAML отвечает только за границы jobs, transport handoff и маршрутизацию runner; prepared-база, reservations, publication intents и cleanup остаются авторитетными локальными ресурсами `v8-ci`.

**Tech Stack:** Rust 2024, Clap, Serde YAML/JSON, Tokio, cap-std/cap-fs-ext, SHA-256, reqwest, zip, GitFlic CI YAML, Bash/PowerShell contract tests.

**Spec:** `docs/specs/2026-08-29-staged-ci-continuation-cleanup-design.md`

## Global Constraints

- Rust toolchain: `1.98.0`; все Rust-команды выполнять как `cargo +1.98.0 ...`.
- Сохранять значения exit codes `0/1/2/3/130` и legacy schema v1 single-process semantics.
- Не переносить checkout, `.git`, `1Cv8.1CD`, `.dt`, project files или секреты через handoff.
- Managed state root, CI export root, immutable `runner_instance_id`, lease/recovery limits и trusted binary задаются только host policy.
- Все filesystem trust boundaries используют no-follow проверки; Windows дополнительно отклоняет junction/reparse chains.
- Не добавлять автоматический re-prepare/re-checkout fallback при потере state или handoff.
- Не добавлять новые shell orchestrators; GitFlic YAML только вызывает публичный `v8-ci` CLI.
- GitLab live adapter не входит в эту реализацию; CI-neutral contracts и provider boundary обязаны позволить его добавить без изменения core.
- Не изменять версию в `Cargo.toml`, не создавать tag/GitHub Release/assets, не выполнять commit или push без отдельного прямого указания пользователя.
- `CHANGELOG.md` изменять по `.agents/skills/maintaining-changelog/SKILL.md`; до разрешения версии не добавлять секцию выпущенной `0.1.6`.
- После каждого task отмечать его checkbox-steps только по свежему test evidence.

## Plan Review Gates

- [x] Round 1 — `gpt-5.6-sol`, high: выявлены durable-reservation/trusted-bootstrap gaps и несогласованности plan/cleanup/handoff; замечания проверены по коду и учтены в плане.
- [x] Round 2 — `gpt-5.6-sol`, high: закрыты immutable-context, segment-secret,
  frontier-delta, emergency-cleanup, pinned-handle import, bootstrap gate и точные
  diagnostic/release/rendering test gaps.

## Текущий статус выполнения — 2026-08-30

**Текущий этап:** Task 16, финальный requirement-аудит; Task 17 завершён.

Завершено и зафиксировано:

- Tasks 1–12: core continuation, bounded handoff, durable state, release/notify и cleanup реализованы; два раунда `gpt-5.6-sol` high review проведены, подтверждённые замечания исправлены.
- Task 13: документация CLI/config обновлена. После того как владелец самостоятельно
  увеличил версию, Changelog для `0.1.6` подготовлен по проектному skill и зафиксирован
  локальным commit `fd7a6ed`; tag/GitHub Release и публикация версии не выполнялись.
- Task 14, Linux: SPPR переведён на отдельные `v8_ci -> report_publish -> [release] -> notify_send -> cleanup`; continuation jobs работают с `GIT_STRATEGY: none`, shell-оркестраторы удалены из исполняемого пути, policy и trusted binary установлены. Нормализованный GitFlic context формируется самим `v8-ci` из predefined variables вместо первоначально запланированного inline JSON.
- Task 15, применимая локальная матрица: Windows `fmt`, `clippy` и полный `cargo test --all-targets` проходят; segmented/replay/handoff/security E2E входят в этот прогон. EDT-MCP проверка исключена по прямому указанию владельца.
- Live pipeline 378: `v8_ci` зелёный; живые heartbeat-логи и успешный handoff подтверждены. В live-run найдены два отдельных дефекта downstream и покрыты RED/GREEN regression tests: служебные test artifacts попадали в Allure input, а file cleanup зависел от уже удалённого checkout.
- Стартовая строка `v8-ci version <version>` реализована и проверена до первого progress message; commit `c40bdbc` отправлен в `feat_main_v1`.
- Исправления downstream зафиксированы в `f155dc7`, полный `fmt`/`clippy`/`cargo test --all-targets` прошёл, trusted Linux binary SHA-256 `0687e7403ed32f0ab6786e338ada1ab68b0a6dd53c4c5dda617e18f4053a12ac` установлен вместе с согласованным manifest.
- Live pipeline 379 (`a3bfd17`) завершён `SUCCESS`: jobs 1537 `v8_ci`, 1538 `report_publish`, 1539 `notify_send`, 1540 `cleanup` зелёные. Continuation jobs подтвердили checkout disabled; в каждой trace первая строка CLI — `v8-ci version 0.1.5`.
- Durable run pipeline 379 terminal/success, все шаги succeeded, `database_payloads` пуст, errors/warnings и незавершённые publication/notification intents отсутствуют. Allure report 28 опубликован, persisted Telegram outcome — `sent`.
- Финальный review round 1 (`gpt-5.6-sol`, high) завершён. Подтверждённые замечания исправлены: blanket `allow_failure:true` заменён точным `exit_codes: 1`, Windows secrets path вынесен из checkout, YAxUnit/VA artifacts перенесены в portable namespace `results/tests/...`. Коммиты `91d06c7` (`v8-ci`) и `6df90edd` (СППР) отправлены; целевые Rust tests и staged YAML contract прошли.
- После live-разбора pipeline 381–388 исправлена классификация VA: подтверждённый
  Allure test failure при timeout теперь запускает предусмотренный retry, а чистый
  инфраструктурный timeout остаётся infra failure. Исправление `3c23b27` отправлено.
- Bootstrap теперь печатает версию `v8-ci`, статическую и runtime-валидацию вместе с
  версией `v8-runner`; исправление `e2db227` отправлено. Trusted Linux binary
  `v8-ci 0.1.5` установлен с SHA-256
  `96c0b4d30cb6f650d32c73fba341c71737849960d6ad14db1cf5925a2820cae7`, manifest
  совпадает с executable.
- Live pipeline 389 для SPPR commit `7a269c8669e612775b32b9b54aea190e2966379b`
  завершён `SUCCESS`: `bootstrap`, `v8_ci`, `report_publish`, `notify_send`, `cleanup`
  зелёные. Первая VA attempt достигла разрешённого timeout 20 минут после
  подтверждённых test failures, retry выполнил 111/111 сценариев за 10 мин 39 сек.
  `notify_send` завершён `SUCCESS`, то есть Telegram transport принял отправку;
  пользовательское получение сообщения ещё требует подтверждения владельца.
- Live pipeline 397 для временной feature-release проверки завершён `SUCCESS`: bootstrap,
  v8_ci, report_publish, release_develop, notify_send_develop и cleanup_develop зелёные;
  GitFlic Release содержит `snapshot-033faafb072a` с `sppr-snapshot.cf.zip`.
- Task 17 Steps 1–5 выполнены и зафиксированы в SPPR commits `36bd985f`, `77c5a599`,
  `21314a9d`; contract tests и scoped review прошли. Ожидается terminal-success
  актуального обычного branch pipeline после Task 17 (pipeline 400).
- Task 17 Step 6 завершён: commits `36bd985f`, `77c5a599`, `21314a9d` отправлены в
  SPPR, а pipeline 400 завершён `SUCCESS` с зелёными bootstrap, v8_ci,
  report_publish, notify_send и cleanup.
- По итогам финального review round 2 исправлены два замечания в Task 17: commit
  `51e97569` удалил `allow_failure` из финальных cleanup jobs (fail-closed) и
  закрепил Windows на логическом pipeline `ci` без release/notify-маршрутов.
  Контрактные проверки `test-gitflic-ci.sh` и `test-remote-pipeline.ps1` прошли;
  scoped review round 2 дал verdict `PASS / ready to merge`.
- Владелец проекта подтвердил получение Telegram-сообщений в целевом чате; Task 16
  Step 8 закрыт пользовательским подтверждением 2026-08-31.
- Task 14 Step 8 закрыт на Windows: SPPR staged contracts и secret-scoping tests прошли,
  runtime E2E выполнил `ci` через `v8.prepare -> v8.test.yaxunit -> v8.test.va ->
  report.publish -> v8.cleanup` без Telegram variables и с нулём подключений к HTTP
  sentinel. Отдельный real-SPPR Windows run подтвердил ноль Telegram-запросов и cleanup,
  но cold `v8.prepare` достиг 10-минутного timeout; это остаётся открытым live evidence
  Task 16, а не закрывается runtime harness.
- Task 15 Step 5 закрыт двумя чистыми single-process file-run
  `05a67c53-3e95-4118-bedd-bba80fd42fec` и
  `ddf367bf-277a-4d17-b414-5ea106ba8252`: одинаковый исходный seed, успешные
  prepare/tests/report/CF/ZIP/cleanup и отсутствие оставшихся database payloads.
- Task 15 Step 6 закрыт isolated server acceptance: owner/competitor reservation,
  прямой export CF и crash recovery для `intent`, `denied`, `quiesced`, `exported`
  подтверждены; sessions восстановлены, leases/resources освобождены, acceptance Ref и
  специальный binary удалены, production Ref/binary не затронуты.

Осталось:

- завершить полную live Linux/Windows failure matrix и release/tag evidence, после чего
  удалить legacy release publisher;
- выполнить финальный requirement-by-requirement audit; checkbox ниже не отмечаются без
  точного evidence.

---

### Task 1: Schema v2, canonical invocation context and host policy

**Files:**
- Create: `src/ci_context.rs`
- Create: `src/config/snapshot.rs`
- Modify: `src/config/mod.rs`
- Modify: `src/config/model.rs`
- Modify: `src/config/validate.rs`
- Modify: `src/lib.rs`
- Modify: `src/main.rs`
- Test: `tests/config.rs`
- Test: `tests/fixtures/config/schema-v2.yaml`

**Interfaces:**
- Produces: `CiContext`, `CiProvider`, `RefKind`, `ProjectIdentity`, `CanonicalConfigSnapshot`, `SecretRef`, `ResourceProvenance`, `HostPolicy::continuation()`.
- Produces: schema v2 nested `report.publish`, `release.publish`, `notify.send`, `cleanup` while preserving schema v1 DTO resolution.
- Consumes later: Tasks 2-14 use the canonical snapshot and normalized context; no later task may read GitFlic variables directly.

- [x] **Step 1: Write failing schema/context tests**

```rust
#[test]
fn schema_v2_resolves_nested_providers_and_rejects_mixed_v1_v2() {
    let config = resolve_fixture("schema-v2.yaml", Selection {
        profile: None,
        pipeline: Some("ci-develop".to_owned()),
    });
    assert_eq!(config.version, 2);
    assert!(config.providers.report_publish.is_some());
    assert!(config.providers.release_publish.gitflic.is_some());
    assert!(config.providers.notify_send.telegram.is_some());
    assert!(resolve_text("version: 2\ngitflic: {}\nrelease: {}\n").is_err());
}

#[test]
fn canonical_snapshot_has_secret_names_but_never_values() {
    let (resolved, snapshot) = resolve_v2_with_env([("TELEGRAM_TOKEN", "s3cret")]);
    let json = serde_json::to_string(&snapshot).unwrap();
    assert!(json.contains("TELEGRAM_TOKEN"));
    assert!(!json.contains("s3cret"));
    let reordered = same_snapshot_with_different_map_insertion_order(&snapshot);
    assert_eq!(snapshot.fingerprint(), reordered.fingerprint());
    assert_ne!(snapshot.fingerprint(), snapshot_with_changed_ref(&snapshot).fingerprint());
    drop(resolved);
}

#[test]
fn initial_segment_does_not_resolve_later_provider_secrets() {
    let initial = resolve_segment("ci-develop", "v8.test.va", empty_env());
    assert!(initial.is_ok());
    assert!(resolve_segment("ci-develop", "release.publish", empty_env()).is_err());
    assert!(resolve_segment("ci-develop", "notify.send", empty_env()).is_err());
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test config -- --nocapture`

Expected: FAIL because schema v2 and `CanonicalConfigSnapshot` do not exist.

- [x] **Step 3: Add normalized context and canonical snapshot DTOs**

```rust
#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct CiContext {
    pub provider: CiProvider,
    pub project: ProjectIdentity,
    pub pipeline_id: String,
    pub pipeline_number: Option<String>,
    pub logical_job_name: Option<String>,
    pub commit_sha: String,
    pub ref_name: String,
    pub ref_kind: RefKind,
    pub source: Option<String>,
    pub actor: Option<String>,
    pub pipeline_url: Option<Url>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct CanonicalConfigSnapshot {
    pub schema_version: u8,
    pub project_root: PathBuf,
    pub selected_profile: Option<String>,
    pub selected_pipeline: String,
    pub canonical: serde_json::Value,
    pub secret_refs: BTreeSet<SecretRef>,
    pub resources: BTreeMap<String, ResourceProvenance>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub enum ResourceProvenance {
    Managed { resource_id: String },
    ProviderRemote,
    ProjectBound { canonical_path: PathBuf },
}
```

`ProjectIdentity::new` must normalize CI server origin/namespace/project and validate lengths; `CanonicalConfigSnapshot::fingerprint` must hash canonical JSON with stable map order.

- [x] **Step 4: Extend host policy without project-YAML escape hatches**

Add required continuation fields to `HostPolicy` and `RawHostPolicy`:

```rust
pub struct ContinuationPolicy {
    pub managed_state_roots: BTreeMap<String, PathBuf>,
    pub ci_export_roots: Vec<PathBuf>,
    pub durable_lock_root: PathBuf,
    pub runner_instance_id: String,
    pub process_lease: Duration,
    pub max_handoff_bytes: u64,
    pub max_handoff_files: u32,
    pub max_handoff_file_bytes: u64,
    pub trusted_tool_roots: Vec<PathBuf>,
    pub trusted_release_manifest: PathBuf,
}
```

Policy validation pins exact product/version/SHA-256 in a manifest outside checkout and
handoff. Bootstrap resolves the current executable no-follow below a trusted tool root,
checks manifest digest/product/version plus Unix owner/mode or Windows owner/ACL/reparse
chain, and does so before any mutable managed state is opened. Self-signed adjacent
checksums are rejected. Schema v1 and commands without segmented flags remain valid with
`ContinuationPolicy::disabled()`.

- [x] **Step 5: Parse providers without resolving secret values**

Keep v1 top-level `allure/gitflic/telegram` mapping unchanged. For v2 accept only nested
provider blocks. Initial parse/canonicalization persists only `SecretRef { env_name }`; it
must not read values merely because a provider appears later in the selected pipeline.
After Task 2 computes the current non-terminal frontier delta, hydrate only secret refs and
runtime capabilities consumed by that delta. A missing later GitFlic/Telegram secret cannot
fail the prepare/test segment; it must fail the exact provider continuation before execution.

- [x] **Step 6: Add trusted-bootstrap and resource-provenance tests**

Test exact pinned binary acceptance, wrong digest/version/root/owner/mode/ACL and
symlink/junction/reparse rejection before RunStore creation. Test every canonical path is
typed `project-bound` and managed/provider resources contain no checkout locator.

- [x] **Step 7: Run GREEN and regression tests**

Run: `cargo +1.98.0 test --locked --test config`

Expected: PASS, including all legacy v1 fixtures and new v2 tests.

---

### Task 2: Planner cleanup, typed gates and segmentation checkpoints

**Files:**
- Modify: `src/config/model.rs`
- Modify: `src/config/validate.rs`
- Modify: `src/domain/step.rs`
- Modify: `src/domain/plan.rs`
- Modify: `src/planner.rs`
- Modify: `src/config/snapshot.rs`
- Modify: `src/scheduler.rs`
- Modify: `src/composition.rs`
- Create: `src/steps/cleanup.rs`
- Modify: `src/steps/mod.rs`
- Test: `tests/planner.rs`
- Test: `tests/config.rs`

**Interfaces:**
- Produces: `StepKind::Cleanup`, `ArtifactKind::ReleaseArchive`, `Dependency::AllSelectedTestsSucceeded`, `Plan::prefix_through(&StepId)`, `ExecutablePlanSnapshotV1`.
- Produces: stable `exec.<ordinal>` identities and serialized checkpoint/effective-state metadata.
- Consumes: Task 1 provider enablement and schema version.

- [x] **Step 1: Write failing planner contract tests**

```rust
#[test]
fn v2_make_and_release_have_typed_dependencies_and_cleanup_is_terminal() {
    let plan = plan_v2("ci-develop");
    assert_eq!(plan.dependencies(&id("v8.make.cf")), Some(&[
        Dependency::artifact(id("v8.prepare"), ArtifactKind::PreparedInfobase),
        Dependency::all_selected_tests_succeeded(vec![id("v8.test.yaxunit"), id("v8.test.va")]),
    ][..]));
    assert_eq!(plan.nodes().last().unwrap().id(), &id("v8.cleanup"));
}

#[test]
fn prefix_through_rejects_unknown_or_forward_dependency_targets() {
    let plan = plan_v2("ci-develop");
    let prefix = plan.prefix_through(&id("report.publish")).unwrap();
    assert_eq!(prefix.nodes.last().unwrap().id(), &id("report.publish"));
    assert!(plan.prefix_through(&id("missing")).is_err());
}

#[test]
fn executable_plan_snapshot_round_trips_exec_without_exposing_secret_values() {
    let plan = plan_with_exec_and_secret_ref();
    let bytes = serde_json::to_vec(&ExecutablePlanSnapshotV1::from_plan(&plan)).unwrap();
    assert!(!String::from_utf8_lossy(&bytes).contains("secret-value"));
    let restored = ExecutablePlanSnapshotV1::decode_strict(&bytes).unwrap().into_plan().unwrap();
    assert_eq!(restored.exec("exec.1").unwrap().command, plan.exec("exec.1").unwrap().command);
    assert_eq!(restored.exec("exec.1").unwrap().args, plan.exec("exec.1").unwrap().args);
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test planner`

Expected: FAIL because cleanup, release archive and successful-test gate are missing.

- [x] **Step 3: Implement v2 validation and graph semantics**

Reject v2 pipelines when prepare is not followed eventually by cleanup, make lacks an earlier prepare, release lacks earlier make, cleanup is not last, or retry appears on non-test steps. Preserve v1 legacy `release` semantics exactly.

Add exhaustive scheduler/composition handling in the same slice: successful-test gate
skips make/release after any selected test failure, and the initial cleanup executor uses
the existing idempotent RunStore cleanup primitive. Task 9 later adds retained/manual and
server-specific cleanup lifecycle; Task 2 must compile and execute a minimal real cleanup,
not a placeholder arm.

- [x] **Step 4: Implement stable frontier selection**

```rust
pub struct PlanPrefix<'a> {
    pub target: &'a StepId,
    pub nodes: Vec<&'a PlanNode>,
}

impl Plan {
    pub fn prefix_through(&self, target: &StepId) -> Result<PlanPrefix<'_>, PlannerError>;
}
```

The prefix contains YAML ordinal `<= target.ordinal`, validates every dependency is at/before the frontier and leaves the full plan unchanged for JSON output.

- [x] **Step 5: Add a strict lossless executable-plan snapshot**

`ExecutablePlanSnapshotV1` serializes/deserializes all normalized built-in and exec
payloads (command, args, cwd, timeout and env `SecretRef`s), dependencies, ordinal,
publish mode, cleanup/provider effective state and independent plan schema version.
Public diagnostic `plan.json` remains redacted, while the authoritative snapshot is
private managed state with its own integrity hash. Bounded deserialization validates
Step IDs against the decoded plan and rejects unknown fields/versions.

- [x] **Step 6: Reject project-bound continuation delta before filesystem access**

Add `Plan::validate_continuation_delta(prefix, persisted_completions)` which ignores already
terminal nodes in the ordinal prefix and validates only non-terminal nodes that the current
segment will execute. Reject a delta consuming `ResourceProvenance::ProjectBound`. A test
deletes the checkout after the first job: continuation to report/release/notify/cleanup
passes with persisted prepare/test completions, while a remaining exec/EPF/project input is
rejected without attempting `metadata/open` on the dormant checkout.

- [x] **Step 7: Run GREEN and full planner/config regression**

Run: `cargo +1.98.0 test --locked --test planner --test config`

Run: `cargo +1.98.0 check --locked --all-targets`

Expected: PASS.

---

### Task 3: Managed run identity and canonical state layout

**Files:**
- Create: `src/continuation/mod.rs`
- Create: `src/continuation/identity.rs`
- Modify: `src/lib.rs`
- Modify: `src/run_store.rs`
- Test: `tests/run_store.rs`
- Test: `tests/continuation.rs`

**Interfaces:**
- Produces: `ProvisionalInvocationIdentity`, `RunIdentity`, `TrustedBinaryIdentity`, `ManagedRunLocator`, `RunStore::create_invocation`, `RunStore::bind_plan`, `RunStore::open_managed`.
- Persists: immutable `ci-context.json`, `identity.json`, `config.snapshot.json`,
  executable `plan.json`, integrity hashes and run registry beneath
  `<managed-root>/<project-key>/<pipeline-id>/<run-id>/`.
- Consumes: Task 1 context/snapshot and Task 2 full plan.

- [x] **Step 1: Write failing managed-layout and identity tests**

```rust
#[test]
fn managed_run_is_bound_to_project_pipeline_commit_runner_config_and_binary() {
    let store = create_managed_fixture();
    for foreign in foreign_identities_one_field_at_a_time() {
        assert!(RunStore::open_managed(store.locator(), &foreign).is_err());
    }
}

#[test]
fn local_plan_and_snapshot_tampering_fail_closed() {
    let store = create_managed_fixture();
    std::fs::write(store.root().join("plan.json"), b"{}").unwrap();
    assert!(RunStore::open_managed(store.locator(), store.identity()).is_err());
}

#[test]
fn malformed_yaml_is_recorded_after_bootstrap_and_before_plan_binding() {
    let result = invoke_with_malformed_project_yaml();
    assert_eq!(result.exit, AppExitCode::Config);
    assert_eq!(result.index_matches(), 1);
    assert_eq!(result.lifecycle(), "cleanup-pending");
    assert!(result.identity().config_fingerprint.is_none());
}

#[test]
fn failed_binary_bootstrap_creates_no_invocation_or_resource() {
    let result = invoke_with_untrusted_binary();
    assert!(result.managed_roots_are_empty());
}

#[test]
fn continuation_context_must_match_immutable_authoritative_context() {
    let run = create_managed_fixture();
    for changed in contexts_with_one_field_changed(run.context()) {
        assert!(run.open_continuation(&changed).is_err());
    }
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test continuation --test run_store`

Expected: FAIL because managed continuation modules do not exist.

- [x] **Step 3: Create a provisional invocation before reading project YAML**

After trusted binary, policy and minimal context validation, persist canonical
`ci-context.json` and atomically index a `ProvisionalInvocationIdentity` containing
project/pipeline/commit/runner/run, `ci_context_sha256` and native outcome lifecycle, but no
config/plan hashes. Only then load YAML. Config/plan failure
transitions the exact invocation to `cleanup-pending`; bootstrap failure creates no state.
`RunStore::bind_plan` is one-shot and atomically adds canonical config fingerprint and
executable-plan hash.

- [x] **Step 4: Add explicit immutable bound run identity**

```rust
#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct RunIdentity {
    pub project: ProjectIdentity,
    pub pipeline_id: String,
    pub commit_sha: String,
    pub runner_instance_id: String,
    pub ci_context_sha256: String,
    pub config_fingerprint: String,
    pub plan_sha256: String,
    pub binary: TrustedBinaryIdentity,
}
```

Use a SHA-256 project-key path component instead of raw namespace/project text. Verify all identity fields before opening resource registry or importing handoff.

Every explicit continuation context and diagnostic handoff context must exactly match the
authoritative context/hash before provider mutation. In particular `ref_name`, `ref_kind`,
commit, provider and project identity cannot be replaced by downstream CI variables.

- [x] **Step 5: Persist canonical state atomically**

Reuse existing `atomic_json`, directory capability, hashing and Windows reparse guards. Store snapshot and plan once; reject replacement. Keep result/diagnostic artifacts and database payload registry inside the authoritative run root.

- [x] **Step 6: Run GREEN and RunStore regressions**

Run: `cargo +1.98.0 test --locked --test continuation --test run_store`

Expected: PASS.

---

### Task 4: Durable prepared-resource reservation between jobs

**Files:**
- Create: `src/continuation/reservation.rs`
- Modify: `src/continuation/mod.rs`
- Modify: `src/infobase/lock.rs`
- Modify: `src/infobase/mod.rs`
- Modify: `src/infobase/file.rs`
- Modify: `src/infobase/server.rs`
- Modify: `src/composition.rs`
- Modify: `src/steps/cleanup.rs`
- Modify: `src/run_store.rs`
- Test: `tests/reservation.rs`
- Test: `tests/file_prepare.rs`
- Test: `tests/server_provider.rs`

**Interfaces:**
- Produces: `DurableReservation`, `ReservationIdentity`, `ReservationResource`, `ReservationLifecycle`, `ReservationStore::claim/continue_owner/release`.
- Persists reservations below administrative `durable_lock_root`; uses a short OS lock only to guard atomic state transitions, never as cross-job ownership itself.
- Consumes: Task 3 exact run identity and Task 1 policy root; Tasks 7-12 may use prepared resources only through an active matching reservation.

- [x] **Step 1: Write failing cross-process ownership tests**

```rust
#[test]
fn prepare_exit_keeps_reservation_until_owner_cleanup() {
    let prepared = child_prepare_then_exit();
    assert!(foreign_run_claim(prepared.resource()).is_err());
    assert!(owner_continue(prepared.run_identity()).is_ok());
    run_public_cleanup_pipeline(prepared.run_identity()).unwrap();
    assert!(foreign_run_claim(prepared.resource()).is_ok());
}

#[test]
fn reservation_binds_profile_locator_and_full_run_identity() {
    let reservation = claim_server_prepare();
    for foreign in foreign_reservation_identities_one_field_at_a_time() {
        assert!(reservation.continue_owner(&foreign).is_err());
    }
}

#[test]
fn reservation_claim_and_resource_mutation_crashes_reconcile_or_fail_closed() {
    for point in [BeforeClaimWrite, AfterClaimWrite, BeforeResourceMutation, AfterResourceMutation] {
        let restarted = crash_and_restart_prepare(point);
        assert!(restarted.exact_owner_reconciled() || restarted.is_fail_closed());
        assert!(!restarted.foreign_mutation_succeeded());
    }
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test reservation`

Expected: FAIL because prepared ownership currently depends on an in-memory lease/OS
file handle that disappears when the producer exits.

- [x] **Step 3: Implement durable reservation state and atomic transitions**

```rust
#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct DurableReservation {
    pub version: u8,
    pub identity: ReservationIdentity,
    pub profile: String,
    pub resource: ReservationResource,
    pub lifecycle: ReservationLifecycle,
}
```

Store project/pipeline/run/commit/runner identity, profile, typed file resource ID or
server Ref and lifecycle. Under a short exclusive OS lock, validate the existing record,
write a sibling temp file, fsync and atomically replace. Foreign/stale identities cannot
claim or use the resource; only exact `v8.cleanup`/manual cleanup releases it.

- [x] **Step 4: Attach reservations to prepared publication and continuation hydration**

File prepare registers its exact managed payload; server prepare reserves
`databases.prepare` before restore/update. Persist only typed locators, never an externally
trusted absolute database path from handoff. Rehydrate ownership after every process exit
and verify it before test/make/cleanup operations.

- [x] **Step 5: Cover retained and crash states**

`cleanup.enabled:false` keeps reservation active. A crash between reservation state write
and resource mutation reconciles by journal phase; ambiguous state fails closed and never
allows a foreign mutation.

Integrate the Task 2 public `v8.cleanup` executor in this slice: normal v2 pipeline cleanup
must release the matching durable reservation after registered payload cleanup. Task 9 adds
retain/manual/server-barrier lifecycle, but Task 4 GREEN cannot leave a reservation behind
after an ordinary successful public pipeline.

- [x] **Step 6: Run GREEN and provider regressions**

Run: `cargo +1.98.0 test --locked --test reservation --test file_prepare --test server_provider`

Expected: PASS.

---

### Task 5: Bounded one-time handoff contract

**Files:**
- Create: `src/continuation/handoff.rs`
- Modify: `src/continuation/mod.rs`
- Modify: `src/run_store.rs`
- Modify: `src/domain/step.rs`
- Modify: `Cargo.toml`
- Test: `tests/handoff.rs`

**Interfaces:**
- Produces: `HandoffManifestV1`, `HandoffArtifact`, `HandoffExporter`, `HandoffImporter`.
- Handoff whitelist is exact: `handoff.json`, diagnostic copies of `run.json` and
  `plan.json`, normalized non-secret context, manifests plus registered YAxUnit/VA
  results needed by report, report provider result/emailable HTML needed by notify, and
  release-archive metadata/provider result needed by notify. The archive bytes, databases,
  checkout and secret values are forbidden.
- Consumes: Task 3 authoritative state and policy-approved export roots.

- [x] **Step 1: Write failing handoff safety tests**

```rust
#[test]
fn handoff_contains_only_bounded_metadata_and_no_database_or_secret() {
    let exported = export_fixture();
    let bytes = std::fs::read(exported.join("handoff.json")).unwrap();
    let text = String::from_utf8(bytes).unwrap();
    assert!(!text.contains("1Cv8.1CD"));
    assert!(!text.contains("prepared.dt"));
    assert!(!text.contains("secret-value"));
}

#[test]
fn report_handoff_round_trips_into_notify_with_exact_whitelist() {
    let imported = export_then_import(report_to_notify_fixture()).unwrap();
    assert!(imported.path("results/publications/report.publish/report.html").is_file());
    assert_eq!(imported.unexpected_paths(), Vec::<String>::new());
}

#[test]
fn rejects_tampered_foreign_oversized_symlink_and_unknown_version_handoff() {
    for case in invalid_handoff_cases() {
        assert!(import(case).is_err(), "case {}", case.name());
    }
}

#[test]
fn protocol_caps_are_exact_and_policy_can_only_lower_them() {
    assert_boundary(64 * 1024 * 1024, 16 * 1024 * 1024, 2048);
    assert_rejected_one_over_each_boundary();
    assert!(policy_with_higher_limits().validate().is_err());
    assert_independent_versions_are_rejected_one_at_a_time();
}

#[test]
fn parent_or_file_swap_between_inspection_and_consumption_is_rejected() {
    for case in race_swap_cases_for_current_platform() {
        assert!(import_with_swap_hook(case).is_err());
    }
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test handoff`

Expected: FAIL because handoff types and import/export do not exist.

- [x] **Step 3: Implement manifest and bounded validation**

```rust
#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct HandoffManifestV1 {
    pub version: u8,
    pub run_id: Uuid,
    pub identity_sha256: String,
    pub generation: u64,
    pub nonce: String,
    pub frontier: StepId,
    pub outcomes: BTreeMap<StepId, StepState>,
    pub artifacts: Vec<HandoffArtifact>,
}
```

Enable `uuid`'s existing serde feature and add bounded `Deserialize` for `StepId`; reject
empty/oversized/unknown IDs and then verify each ID exists in the authoritative executable
plan. Validate the fixed protocol caps (64 MiB total, 16 MiB/file, 2048 files), optionally
lower policy caps, exact positive whitelist, relative paths, regular file type, SHA-256,
no-follow parent chain and authoritative registry match before any mutable transition.
Check handoff, RunStore, executable-plan and config schema versions independently.

Open the approved import root, every ancestor and each final regular file through pinned
directory capabilities/handles. Size/hash/import must read the same final file handle that
was validated; never re-open by ambient path after inspection. Reuse RunStore no-follow
final opens and Windows parent stabilization. Race tests swap a parent and final file
between inspect/consume on Linux symlinks and Windows junction/reparse points.

- [x] **Step 4: Implement atomic export under approved CI export root**

Create a new temporary sibling directory, write/fsync manifest and bounded files, then atomic rename to the exact `--handoff-out` directory. Reject absolute/unapproved output, existing symlink/junction/reparse parents and cross-root rename.

- [x] **Step 5: Run GREEN including Windows reparse tests**

Run: `cargo +1.98.0 test --locked --test handoff`

Expected: PASS.

---

### Task 6: Generation claim, process lease and crash reconciliation

**Files:**
- Create: `src/continuation/generation.rs`
- Modify: `src/continuation/handoff.rs`
- Modify: `src/run_store.rs`
- Test: `tests/continuation.rs`
- Test: `tests/handoff.rs`

**Interfaces:**
- Produces: `GenerationState::{Ready, Claimed, Executing, HandoffPending, Exported}`, `AttemptId`, `GenerationLease`, `RunStore::reconcile_generation`.
- Enforces: one CAS claim, same-attempt recovery only, journal-driven step recovery and export-only recovery after `handoff-pending`.

- [x] **Step 1: Write failing concurrency/crash tests**

```rust
#[test]
fn exactly_one_concurrent_attempt_claims_a_generation() {
    let results = race_two_claims_same_generation();
    assert_eq!(results.iter().filter(|r| r.is_ok()).count(), 1);
}

#[test]
fn stale_replayed_or_reused_nonce_generation_is_rejected() {
    let exported = consume_generation_once();
    assert!(claim_again(exported.generation, exported.nonce.clone()).is_err());
    assert!(claim_stale(exported.generation - 1).is_err());
}

#[test]
fn crash_recovery_never_reexecutes_an_exported_or_terminal_step() {
    let run = crash_fixture(GenerationState::HandoffPending);
    let recovered = run.reconcile().unwrap();
    assert_eq!(recovered.executed_steps(), Vec::<StepId>::new());
    assert_eq!(recovered.exports(), 1);
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test continuation --test handoff`

Expected: FAIL because durable generations do not exist.

- [x] **Step 3: Implement monotonic durable generation transitions**

Persist `attempt_id`, nonce, state, process lease deadline, journal cursor and pending export metadata atomically. Reject backward transitions, nonce reuse, stale generation, foreign attempt before lease expiry and second execution after `exported`.

- [x] **Step 4: Implement bounded reconciliation**

After an expired process lease: recover `executing` only from durable step journal; recover `handoff-pending` by repeating atomic export of already registered results; fail closed on ambiguous external mutation.

- [x] **Step 5: Run GREEN and cross-process tests**

Run: `cargo +1.98.0 test --locked --test continuation --test handoff -- --nocapture`

Expected: PASS.

---

### Task 7: Segmented public CLI and scheduler frontier execution

**Files:**
- Modify: `src/cli.rs`
- Modify: `src/main.rs`
- Modify: `src/lib.rs`
- Modify: `src/scheduler.rs`
- Modify: `src/composition.rs`
- Modify: `src/continuation/mod.rs`
- Test: `tests/cli.rs`
- Test: `tests/e2e_cli.rs`
- Test: `tests/continuation.rs`

**Interfaces:**
- Public CLI: `run <pipeline> [--through <step> --handoff-out <dir> --context <json>]`
  and `continue [--handoff <dir>] --context <json> --through <step>
  [--handoff-out <dir>]`. Missing `--handoff` is accepted only for exact indexed
  cleanup lookup with target `v8.cleanup`.
- Produces: `Scheduler::run_prefix`, continuation hydration and an emergency cleanup path
  for unbound provisional invocations. Task 12 owns cumulative native outcome semantics.
- Preserves: `v8-ci run <pipeline> --profile ...` full single-process behavior without handoff.

- [x] **Step 1: Write failing CLI and three-process E2E tests**

```rust
#[test]
fn exposes_continue_and_requires_paired_segment_flags() {
    command().args(["continue", "--help"]).assert().success();
    command().args(["run", "ci", "--through", "v8.prepare"]).assert().failure();
}

#[test]
fn three_processes_continue_one_run_without_repeating_steps() {
    let first = run_through("v8.test.va");
    let second = continue_through(&first.handoff, "report.publish");
    let third = continue_through(&second.handoff, "v8.cleanup");
    assert_eq!(third.run_id, first.run_id);
    assert_eq!(step_attempts(third.run_root, "v8.prepare"), 1);
}

#[test]
fn cleanup_without_handoff_requires_exactly_one_index_match() {
    assert!(cleanup_lookup(no_matching_runs()).is_err());
    assert!(cleanup_lookup(two_matching_runs()).is_err());
    assert!(cleanup_lookup(one_cleanup_pending_run()).is_ok());
}

#[test]
fn malformed_yaml_provisional_invocation_can_be_emergency_cleaned_without_plan() {
    let failed = invoke_with_malformed_project_yaml();
    let cleaned = cleanup_without_handoff(failed.context()).unwrap();
    assert_eq!(cleaned.lifecycle(), "terminal");
    assert_eq!(cleaned.cumulative_exit(), AppExitCode::Config);
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test cli --test continuation`

Expected: FAIL because `continue` and segmented flags are missing.

- [x] **Step 3: Add CLI argument contracts**

Use Clap `requires`/`conflicts_with` so segmented `run` requires context, through and
handoff-out; final cleanup continuation may omit handoff-out. `continue` must not accept
config/profile/pipeline overrides. Missing handoff is legal only for `--through
v8.cleanup`: search the durable index by exact normalized project/pipeline/commit/runner,
require exactly one `cleanup-pending`/abandoned enabled-cleanup run, and fail closed for
zero/multiple matches.

- [x] **Step 4: Execute only non-terminal nodes in the prefix**

Load the full plan from authoritative state, verify its hash, select ordinal prefix and pass existing terminal completions into scheduler. Never rebuild plan/config from handoff or current working directory.

For an exact indexed provisional invocation that never bound config/plan, route only
`v8.cleanup` to a typed emergency cleanup/finalization implementation. It restores/releases
any bootstrap-created registry/reservation resources, requires no plan and terminalizes the
original config/plan exit; no other continuation target is legal.

- [x] **Step 5: Hydrate only segment capabilities and secrets**

Resolve `SecretRef` values through the same host policy and probe only binaries/services
needed by prefix nodes. Enforce Task 2 resource provenance before filesystem access:
continuation never opens dormant checkout paths; any project-bound EPF/exec/project input
causes a contract error.

- [x] **Step 6: Persist segment outcome and export before process exit**

Persist the typed outcome of the executed delta and complete generation export before
returning process exit. Do not implement cross-generation aggregation here; Task 12 adds
the cumulative classifier with its own RED gate.

- [x] **Step 7: Run GREEN and legacy CLI regression**

Run: `cargo +1.98.0 test --locked --test cli --test e2e_cli --test continuation`

Expected: PASS, including existing full single-process tests.

---

### Task 8: Prepared-base CF creation and deterministic release archive

**Files:**
- Modify: `src/steps/make_cf.rs`
- Modify: `src/composition.rs`
- Modify: `src/infobase/mod.rs`
- Modify: `src/infobase/file.rs`
- Modify: `src/infobase/server.rs`
- Modify: `src/run_store.rs`
- Test: `tests/release_and_integrations.rs`
- Test: `tests/file_prepare.rs`
- Test: `tests/server_provider.rs`

**Interfaces:**
- Produces: `ReleaseArchive { metadata, display_name }`, `release_archive_name(project, context)`.
- File make consumes exact registered `PreparedInfobase::File`; server make exports exact reserved prepare Ref under a durable session barrier.
- Registers `results/release.cf` and deterministic ZIP as `release-archive` without runner build or `.dt` fallback.

- [x] **Step 1: Write failing file/server/archive tests**

```rust
#[test]
fn make_cf_saves_from_registered_prepared_database_without_runner_build() {
    let result = execute_make_from_prepared_file();
    assert_eq!(result.runner_calls(), Vec::<String>::new());
    assert_eq!(result.ibcmd_database(), result.prepared_database());
}

#[test]
fn archive_name_matches_branch_and_tag_contract() {
    assert_eq!(release_archive_name("sppr", branch("develop")).unwrap(), "sppr-snapshot.cf.zip");
    assert_eq!(release_archive_name("sppr", tag("v1.1.1.2")).unwrap(), "sppr-v1_1_1_2.cf.zip");
}

#[test]
fn deterministic_zip_is_byte_identical_and_contains_one_cf() {
    assert_eq!(archive_cf(b"same cf"), archive_cf(b"same cf"));
    assert_eq!(zip_entries(archive_cf(b"same cf")), vec!["release.cf"]);
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test release_and_integrations --test file_prepare --test server_provider -- --nocapture`

Expected: FAIL because make currently invokes runner make/build and no release archive exists.

- [x] **Step 3: Replace file make strategy with direct prepared export**

Verify registered payload ownership, type, metadata and no-follow chain, then invoke `ibcmd infobase config save` (or Designer adapter selected by configured capabilities) against the prepared database. Do not materialize a new database and do not call `v8-runner build/make`.

- [x] **Step 4: Add durable server barrier intent**

Persist barrier phase before deny/terminate/export/allow. Export directly from reserved `databases.prepare`; always reconcile `allow_sessions` after success/error/cancel and retain dirty intent if it cannot be proven complete.

Add parameterized restart/crash-injection tests after each durable phase (`intent`,
`denied`, `quiesced`, `exported`, before/after `allow_sessions`). Every restart must restore
sessions, preserve/clear dirty intent correctly, retain reservation ownership and never
duplicate the CF export.

- [x] **Step 5: Create and register deterministic ZIP**

Use existing `zip` dependency only. Fix entry name, order, DOS timestamp, Unix permissions, compression method/level and extra fields; publish archive via RunStore with canonical display name. Replace only `.` with `_` in a version tag for the filename; keep exact Git tag in release identity.

- [x] **Step 6: Run GREEN across file/server/release tests**

Run: `cargo +1.98.0 test --locked --test release_and_integrations --test file_prepare --test server_provider`

Expected: PASS.

---

### Task 9: Explicit cleanup step, retention and manual cleanup

**Files:**
- Modify: `src/steps/cleanup.rs`
- Modify: `src/steps/mod.rs`
- Modify: `src/composition.rs`
- Modify: `src/run_store.rs`
- Modify: `src/cli.rs`
- Modify: `src/lib.rs`
- Test: `tests/run_store.rs`
- Test: `tests/e2e_cli.rs`
- Test: `tests/server_provider.rs`

**Interfaces:**
- Produces: expanded built-in `v8.cleanup`, `v8-ci cleanup --run-id <uuid>
  [--root-id <policy-root-id>]`, `CleanupMode::{Enabled, Retain}`, exact-run cleanup authorization.
- Cleanup removes only registered database payloads and releases exact server reservation/barrier; report/CF/archive/diagnostics remain.

- [x] **Step 1: Write failing cleanup lifecycle tests**

```rust
#[test]
fn cleanup_step_removes_database_payloads_but_keeps_results() {
    let run = run_through_cleanup();
    assert!(run.database_payloads().is_empty());
    assert!(run.path("results/release.cf").is_file());
    assert!(run.path("results/release-archive.zip").is_file());
}

#[test]
fn retained_run_requires_exact_manual_cleanup_identity() {
    let retained = retained_run();
    assert!(manual_cleanup(foreign_identity(), retained.id()).is_err());
    assert!(manual_cleanup(retained.identity(), retained.id()).is_ok());
}

#[test]
fn manual_cleanup_rejects_raw_path_active_lease_and_unknown_or_ambiguous_root() {
    assert!(cleanup_cli(["--run-id", RUN_ID, "--root", "C:/tmp"]).is_err());
    assert!(manual_cleanup(active_run()).is_err());
    assert!(manual_cleanup_with_root("unknown-root").is_err());
    assert!(manual_cleanup_without_root(two_policy_roots_same_run()).is_err());
}

#[test]
fn next_invocation_never_auto_cleans_terminal_retained_run() {
    let retained = retained_run_with_expired_process_lease();
    start_next_invocation_same_identity();
    assert!(retained.prepared_resource().exists());
    assert!(retained.reservation().is_active());
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test run_store --test e2e_cli --test server_provider`

Expected: FAIL because cleanup is finalization-only and has no CLI step.

- [x] **Step 3: Move resource cleanup into an idempotent built-in step**

Reuse RunStore registry deletion primitives. Make repeated cleanup observe already-removed payloads as reconciled success; any unsafe/mismatched target is infra failure. Do not terminalize lifecycle before the cleanup step or explicit emergency/manual finalization.

- [x] **Step 4: Implement retention and exact manual cleanup**

`cleanup.enabled: false` records disabled/`terminal-retained` state and keeps reservation.
Manual cleanup accepts only exact UUID and optional administrative root ID, searches only
policy roots, rejects raw paths and active leases, restores any server barrier, then opens
the exact managed run by immutable identity. If multiple policy roots contain that UUID and
`--root-id` is absent, fail closed.

- [x] **Step 5: Add next-invocation reconciliation for one exact abandoned run**

Search by normalized project/pipeline/commit/runner identity, require unambiguous single
match, expired lease and lifecycle `cleanup-pending`/abandoned with enabled cleanup, then
resume cleanup. Multiple matches fail closed. Never include `terminal-retained` in automatic
lookup; only the exact manual command may reopen it.

- [x] **Step 6: Run GREEN including Windows junction/reparse cases**

Run: `cargo +1.98.0 test --locked --test run_store --test e2e_cli --test server_provider`

Expected: PASS.

---

### Task 10: Checkout-free GitFlic release provider and reconciliation

**Files:**
- Modify: `src/integrations/mod.rs`
- Modify: `src/integrations/gitflic.rs`
- Modify: `src/steps/publish.rs`
- Modify: `src/composition.rs`
- Modify: `src/config/model.rs`
- Test: `tests/release_and_integrations.rs`

**Interfaces:**
- `ReleaseRequest` consumes only normalized context and registered `ReleaseArchive`.
- GitFlic operations: create/reconcile tag, create/reconcile release, upload/reconcile attachment, delete retained release objects/attachments.
- No `git`, `.git`, checkout or project-path input exists in provider interfaces.

- [x] **Step 1: Write failing API and no-checkout tests**

```rust
#[test]
fn release_provider_works_with_no_checkout_or_git_binary() {
    let request = release_request_from_registry_only();
    let published = publish_against_fake_gitflic(request).unwrap();
    assert_eq!(published.attachment_name, "sppr-snapshot.cf.zip");
}

#[test]
fn conflict_or_timeout_reconciles_exact_tag_commit_and_attachment_hash() {
    let server = fake_gitflic_with_ambiguous_create_then_exact_get();
    let result = publish(server.request()).unwrap();
    assert_eq!(result.upload_count(), 1);
    assert!(publish(tag_at_other_commit()).is_err());
}

#[test]
fn branch_and_tag_release_identity_and_retention_are_exact() {
    let branch = publish(branch_context("develop", "abcdef123456"));
    assert_eq!(branch.tag_name(), "snapshot-abcdef123456");
    assert!(branch.pre_release());
    let tag = publish(tag_context("v1.1.1.2", "fedcba654321"));
    assert_eq!(tag.tag_name(), "v1.1.1.2");
    assert!(!tag.pre_release());
    assert_eq!(tag.commit_id(), "fedcba654321");
    assert_eq!(branch.retention().deleted_release_objects(), 1);
    assert_eq!(branch.retention().deleted_attachments(), 1);
    assert_eq!(branch.retention().retained_git_tags(), vec!["snapshot-old"]);
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test release_and_integrations`

Expected: FAIL because current provider lacks full API-only release lifecycle and archive input.

- [x] **Step 3: Narrow request and implement documented endpoints**

Remove `run_root`/project dependencies from `ReleaseRequest`. Build API paths from validated owner/project configuration, use exact tag/commit/ref_kind rules and upload under `ReleaseArchive.display_name`.

- [x] **Step 4: Persist provider intent before external mutation**

Record operation identity and request hash before POST/DELETE. On 409/timeout/transport ambiguity, GET and compare tagName, commitId, release identity, attachment name/size/hash before deciding success or retry.

- [x] **Step 5: Implement bounded retention without Git-tag deletion promise**

Delete old snapshot release objects/attachments through documented API. Report retained Git tags as a typed provider result; do not call `git push` or claim tags were deleted.

- [x] **Step 6: Run GREEN integration tests**

Run: `cargo +1.98.0 test --locked --test release_and_integrations`

Expected: PASS.

---

### Task 11: Human-readable Telegram notification from normalized run state

**Files:**
- Modify: `src/integrations/mod.rs`
- Modify: `src/integrations/telegram.rs`
- Modify: `src/steps/publish.rs`
- Modify: `src/composition.rs`
- Modify: `src/run_store.rs`
- Test: `tests/release_and_integrations.rs`
- Test: `tests/e2e_cli.rs`
- Create: `tests/fixtures/telegram/success-ru.txt`
- Create: `tests/fixtures/telegram/test-failure-ru.txt`
- Create: `tests/fixtures/telegram/infra-failure-ru.txt`

**Interfaces:**
- `NotificationRequest` consumes `CiContext`, persisted step summaries/durations, cumulative native outcome at notify frontier, optional registered report/diagnostics and optional `ReleaseArchive` metadata.
- Produces locale/timezone formatted message and existing one-media-group transport behavior.

- [x] **Step 1: Write failing exact rendering tests**

```rust
#[test]
fn russian_notification_matches_success_template_and_archive_name() {
    let text = render_ru(successful_develop_fixture());
    assert_eq!(text, include_str!("fixtures/telegram/success-ru.txt"));
}

#[test]
fn test_failure_is_warning_but_infrastructure_is_error() {
    assert_eq!(render_ru(test_failure_fixture()), include_str!("fixtures/telegram/test-failure-ru.txt"));
    assert_eq!(render_ru(infra_failure_fixture()), include_str!("fixtures/telegram/infra-failure-ru.txt"));
}

#[test]
fn locale_timezone_duration_and_size_boundaries_are_stable() {
    assert_eq!(format_duration_ru(Duration::from_secs(3661)), "1 ч 1 мин 1 сек");
    assert_eq!(format_mib_ru(83_466_240), "79,6 МБ");
    assert_eq!(format_time(fixed_utc(), "Europe/Moscow", "ru-RU"), "29.08.26 в 14:37");
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test release_and_integrations --test e2e_cli`

Expected: FAIL because current notification summary lacks normalized context/template fields.

- [x] **Step 3: Build message only from persisted typed state**

Add formatter for `ru-RU`, configured timezone, whole-second durations and MiB with one decimal. Missing optional local context becomes `неизвестно`; required segmented context remains validated earlier.

- [x] **Step 4: Preserve bounded media semantics**

Two files use one media group, one file uses `sendDocument`, none use `sendMessage`. Truncate only on Unicode boundaries while retaining result and unavailable-attachment lines. Keep Telegram at-least-once intent with duplicate-safe run id in diagnostics.

- [x] **Step 5: Run GREEN notification/E2E tests**

Run: `cargo +1.98.0 test --locked --test release_and_integrations --test e2e_cli`

Expected: PASS.

---

### Task 12: Cumulative outcomes, diagnostic-only continuation and local-run compatibility

**Files:**
- Modify: `src/domain/state.rs`
- Modify: `src/scheduler.rs`
- Modify: `src/composition.rs`
- Modify: `src/run_store.rs`
- Modify: `src/lib.rs`
- Test: `tests/scheduler.rs`
- Test: `tests/continuation.rs`
- Test: `tests/e2e_cli.rs`

**Interfaces:**
- Persists native cumulative outcome separately from intermediate process exit.
- Test failure allows report/notify/cleanup; ambiguous infra forbids report/make/release but permits diagnostic-only notify and cleanup when identity is proven.
- Final cleanup exposes cumulative outcome; SPPR adapter alone maps test-only `1 -> 0`.

- [x] **Step 1: Write failing failure-chain tests**

```rust
#[test]
fn test_failure_continues_to_report_notify_cleanup_but_skips_make_release() {
    let run = segmented_test_failure();
    assert_eq!(run.state("v8.make.cf"), StepState::Skipped { reason: dependency_reason() });
    assert_eq!(run.state("release.publish"), StepState::Skipped { reason: dependency_reason() });
    assert_eq!(run.state("notify.send"), StepState::Succeeded);
    assert_eq!(run.state("v8.cleanup"), StepState::Succeeded);
    assert_eq!(run.native_exit(), AppExitCode::Test);
}

#[test]
fn ambiguous_infra_allows_only_diagnostic_notify_and_cleanup() {
    let run = segmented_infra_failure_with_verified_identity();
    assert!(run.state("report.publish").is_skipped());
    assert!(run.state("v8.make.cf").is_skipped());
    assert!(run.state("release.publish").is_skipped());
    assert_eq!(run.notification_mode(), NotificationMode::DiagnosticOnly);
    assert_eq!(run.external_mutations("allure"), 0);
    assert_eq!(run.external_mutations("gitflic-release"), 0);
    assert_eq!(run.state("v8.cleanup"), StepState::Succeeded);
    assert_eq!(run.native_exit(), AppExitCode::Infra);
}

#[test]
fn cancellation_handoff_never_publishes_false_results_but_can_diagnose_and_clean() {
    let run = segmented_cancel_with_verified_identity();
    assert_eq!(run.notification_mode(), NotificationMode::DiagnosticOnly);
    assert_eq!(run.external_mutations("allure"), 0);
    assert_eq!(run.external_mutations("gitflic-release"), 0);
    assert_eq!(run.state("v8.cleanup"), StepState::Succeeded);
    assert_eq!(run.native_exit(), AppExitCode::Cancelled);
}
```

- [x] **Step 2: Run RED tests**

Run: `cargo +1.98.0 test --locked --test continuation --test scheduler --test e2e_cli`

Expected: FAIL until cross-process cumulative outcomes are implemented.

- [x] **Step 3: Implement typed continuation eligibility**

Aggregate every persisted segment outcome into one monotonic native cumulative
`AppExitCode`, stored separately from intermediate process exit. Make eligibility a pure
function of persisted step states, typed provider results and identity confidence. Never
infer success from an intermediate CI job process status. Ambiguous infra/cancel with
verified identity permits only diagnostic Telegram and cleanup; it cannot mutate
Allure/release or report a false test/CF outcome.

- [x] **Step 4: Preserve full local single-process execution**

No segmented flags means one full plan, same new built-ins/providers, no handoff and normal local context fallback. Legacy v1 finish behavior remains covered.

- [x] **Step 5: Run GREEN scheduler/continuation/E2E tests**

Run: `cargo +1.98.0 test --locked --test scheduler --test continuation --test e2e_cli`

Expected: PASS.

---

### Task 13: v8-ci documentation and example configuration

**Files:**
- Modify: `README.md`
- Modify: `docs/architecture.md`
- Modify: `docs/configuration.md`
- Modify: `docs/operations.md`
- Modify: `docs/security.md`
- Modify: `v8ci.example.yaml`
- Conditionally modify: `CHANGELOG.md`

**Interfaces:**
- Documents exact schema v2, context JSON, host policy roots/identity, segmented/local commands, handoff contents, cleanup/recovery and exit mapping.
- Changelog contains only verified user-visible behavior and does not authorize release/version changes.

- [x] **Step 1: Update example and command reference from tested CLI help**

Include:

```text
v8-ci run ci-develop --through v8.test.va --context context.json --handoff-out /srv/gitflic-runner/exports/v8-ci/412-v8-ci
v8-ci continue --handoff handoff-v8-ci --context context.json --through report.publish --handoff-out /srv/gitflic-runner/exports/v8-ci/412-report
v8-ci continue --context context.json --through v8.cleanup
v8-ci run ci-develop --profile file
v8-ci cleanup --run-id 018f0f75-8f2c-7c54-9b0e-7c4e3d0d4581 --root-id gitflic-linux-state
```

- [x] **Step 2: Document operational invariants and failure recovery**

State same-runner requirement, no database in artifacts, one-time generations, lease expiry/reconciliation, cleanup-disabled/manual cleanup and exact exit codes.

- [x] **Step 3: Update security documentation**

Document no-follow/reparse validation, bounded export roots, secret refs instead of secret values, trusted binary/runner identity and API-only release.

- [x] **Step 4: Update changelog only when version authorization exists**

If the user separately authorizes documenting `0.1.6`, add a Russian section grouped by staged CI, prepared release and cleanup. Otherwise leave `CHANGELOG.md` unchanged and keep this checkbox open.

Evidence: владелец увеличил версию, после чего Changelog подготовлен по
`.agents/skills/maintaining-changelog/SKILL.md` и зафиксирован локальным commit `fd7a6ed`.
Это не являлось и не является разрешением на tag/GitHub Release или публикацию artifacts.

- [x] **Step 5: Verify docs against actual CLI/config serialization**

Run: `cargo +1.98.0 run --locked -- --help`

Run: `cargo +1.98.0 run --locked -- continue --help`

Run: `cargo +1.98.0 test --locked --test config --test cli`

Expected: commands and examples match executable behavior; tests PASS.

---

### Task 14: SPPR GitFlic adapter migration and contract tests

**Files in `F:/1C/Projects/RT_VT/sppr_gitflic`:**
- Modify: `v8ci.yaml`
- Modify: `gitflic-ci_linux.yaml`
- Modify: `gitflic-ci_windows.yaml`
- Modify: `tools/ci/tests/test-gitflic-ci.sh`
- Modify: `tools/ci/install-v8-ci.sh` and `tools/ci/tests/test-install-v8-ci.sh` only
  to support operator-controlled atomic installation into a trusted tool root; production
  jobs must not install from checkout.
- Modify: administrative policy outside repository only after resolving its exact path from `V8_CI_POLICY`

**Interfaces:**
- Linux stages: `v8_ci -> report_publish -> [release] -> notify_send -> cleanup`.
- Windows stages: `v8_ci -> report_publish -> cleanup`, no Telegram secret resolution/request.
- Each continuation job uses `GIT_STRATEGY: "none"`, exact `needs`, bounded handoff artifact and singleton runner tag.

- [x] **Step 1: Write failing shell contract tests for staged YAML**

Add assertions equivalent to:

```bash
grep -Fqx '  - report_publish' "${linux_ci}"
grep -Fqx '  - notify_send' "${linux_ci}"
grep -Fqx '  - cleanup' "${linux_ci}"
[[ "$(grep -c 'GIT_STRATEGY: "none"' "${linux_ci}")" -ge 3 ]]
! grep -Fq 'publish-snapshot-release.sh' "${linux_ci}"
! grep -Fq 'run-v8-ci-release.sh' "${linux_ci}"
grep -A12 '^cleanup:' "${linux_ci}" | grep -Fq 'artifacts: false'
! grep -A80 '^v8-ci pipeline:' "${windows_ci}" | grep -Eq 'TELEGRAM|notify.send'
```

- [x] **Step 2: Run RED SPPR contract tests**

Run from SPPR: `bash tools/ci/tests/test-gitflic-ci.sh`

Expected: FAIL because current files have only `v8_ci/release` stages and legacy publishers.

- [x] **Step 3: Migrate `v8ci.yaml` to schema v2**

Define `ci`, `ci-linux`, `ci-develop`, `release` exactly as the spec. Add nested providers and explicit cleanup; release begins with prepare. Preserve current file/server profiles and secret environment names.

- [x] **Step 4: Add normalized invocation context generation inline in YAML**

Use CI variables to create a bounded JSON file for `v8-ci`; do not add a new orchestrator
script. First job verifies the already administratively installed, policy-pinned binary and
performs checkout; no job downloads/installs `v8-ci` from project artifacts. Continuation
jobs verify the same binary identity and do not call Git or read project config.

- [x] **Step 5: Split Linux and Windows jobs**

Every visible stage runs a real segment. Intermediate jobs export only the handoff directory
with short expiration and `artifacts: when: always`; configure supported `allow_failure`
behavior so downstream jobs run after test failure. Final cleanup has `needs` with
`artifacts:false`, no `allow_failure`, can perform exact indexed lookup without handoff and
maps SPPR test-only native exit `1` to process `0`.

Bootstrap must be a separate first command/job gate with no `allow_failure`, or use a
live-proven exact exit-code allowlist that permits only test exit `1` after invocation
creation. Missing/untrusted binary, bootstrap/config/infra/cancel must fail the pipeline,
create no managed resource for pre-bootstrap failure and start no downstream continuation.
Contract tests inspect this distinction rather than accepting blanket `allow_failure:true`.

- [x] **Step 6: Update external policy safely**

Read only variable names from `.env`, resolve the exact policy path, then add administrative
root IDs/paths, export and durable lock roots, immutable runner ID, protocol-bounded lease
limits, trusted tool roots and pinned release manifest. Never print secret values. Verify
the singleton tag belongs to one active physical runner before pipeline execution.

- [x] **Step 7: Run GREEN SPPR contract suite**

Run: `bash tools/ci/tests/test-gitflic-ci.sh`

Run: `bash tools/ci/tests/test-install-v8-ci.sh`

Run: `pwsh -NoProfile -File tools/ci/tests/test-remote-pipeline.ps1`

Expected: PASS.

- [x] **Step 8: Prove Windows adapter does not resolve or send Telegram**

Run the Windows contract/runtime path with Telegram variables absent and an HTTP sentinel.
It must validate/execute `ci`, show `v8_ci -> report_publish -> cleanup`, perform zero
Telegram requests and never require Telegram secret names.

Evidence 2026-08-30: `test-gitflic-ci.sh`, `test-remote-pipeline.ps1`, targeted config
secret-scoping tests and `windows_ci_runtime_does_not_resolve_or_send_telegram` pass on
Windows. Runtime E2E observes zero HTTP-sentinel connections with both Telegram variables
absent and all selected `ci` steps succeeded through cleanup.

---

### Task 15: Full local, security and crash-injection verification

**Files:**
- Modify as findings require: code/tests from Tasks 1-14
- Record evidence in: `docs/specs/2026-08-29-staged-ci-continuation-cleanup-design.md` only if the user wants acceptance evidence embedded there

**Interfaces:**
- Produces fresh evidence for every acceptance group 19.1-19.6 before external deployment.

- [x] **Step 1: Run formatting and static checks**

Run: `cargo +1.98.0 fmt --all -- --check`

Run: `cargo +1.98.0 clippy --locked --all-targets --all-features -- -D warnings`

Expected: PASS with no warnings.

- [x] **Step 2: Run complete Rust suite**

Run: `cargo +1.98.0 test --locked --all-features`

Expected: PASS with zero failed tests on Windows. Run the same fmt/clippy/test matrix in
the trusted Linux build environment and retain both OS logs; neither platform's evidence
substitutes for the other.

- [x] **Step 3: Run segmented E2E and adversarial cases separately**

Run: `cargo +1.98.0 test --locked --test continuation --test handoff -- --nocapture`

Expected: PASS for 3+ processes, replay/concurrency, tamper/foreign/oversize/reparse, crash windows and lost-state fail-closed cases.

- [x] **Step 4: Run SPPR local contract tests**

Run from SPPR: `bash tools/ci/tests/test-gitflic-ci.sh`

Run from SPPR: `pwsh -NoProfile -File tools/ci/tests/test-remote-pipeline.ps1`

Expected: PASS.

- [x] **Step 5: Perform two clean local single-process file runs**

Use the SPPR config/policy and current trusted binary without printing `.env`. Verify distinct run IDs, same seed hash, report/CF/archive retained and all registered database payloads removed after cleanup.

Evidence update (2026-08-31): two clean single-process file runs
`05a67c53-3e95-4118-bedd-bba80fd42fec` and
`ddf367bf-277a-4d17-b414-5ea106ba8252` completed with terminal `success` in distinct
workspaces. Both used image
`registry.gitflic.ru/project/rt-vt/onec-images/sppr-ci:8.5.1.1423_2026.1.2`
(`sha256:d1f2d5004af4576b58955394fee5d3cb69f8166dff29a463e1d0220c121dbfc6`)
and the same immutable seed SHA-256
`0cca199efb4ec9955b8bb1bcef387985f7db102aaf55f6ba0c405da9098a2065`.
In each run `v8.prepare`, YAxUnit (140 passed, 4 skipped), VA (111/111),
`report.publish`, `v8.make.cf` and `v8.cleanup` succeeded. The runs retained registered
CF files of 86,728,143 and 86,720,869 bytes and their corresponding `.cf.zip` archives;
after cleanup both have `database_payloads=[]` and `cleanup.remaining=[]`.

- [x] **Step 6: Perform server-profile reservation/barrier acceptance**

Verify one pipeline owns `sppr_ci_prepare`, a competitor cannot mutate it, CF is exported
from that Ref, sessions are allowed after success/error/cancel and cleanup releases leases
without deleting server Refs. Run the Task 8 crash-injection matrix for every persisted
deny/terminate/export/allow phase in the real server-profile acceptance environment.

Partial evidence: the earlier real server-profile run
`61dba187-13fa-4c8e-bb12-b599d2c3994d` completed with exit 0 (prepare, YAxUnit 144/144
with 4 skipped, VA 111/111 and final cleanup with `remaining=[]`), and
`validate --profile server` passed against the DT image. That run used the earlier pipeline:
its persisted states contain neither `v8.make.cf` nor explicit `v8.cleanup`, so it does not
prove CF export from `sppr_ci_prepare`. It also did not run a real competing owner or inject
crashes at the persisted deny/terminate/export/allow phases. Fresh 2026-08-31 regression
evidence passes (`server_provider` 14/14, `reservation` 2/2, `continuation` 12/12). Эти
ограничения исторического run ниже закрыты отдельной real-environment acceptance.

Completion evidence (2026-08-31): isolated real-environment acceptance выполнил owner
`af5ef5c0-89e8-43c0-b72d-63172b90f75e`, реального конкурента и отдельные crash cases
`intent`, `denied`, `quiesced`, `exported`. CF экспортирован прямо из acceptance Ref без
промежуточного `.dt`; persisted barrier destination исправлен commit `1203771` и покрыт
regression test. После каждого recovery `sessions-deny=off`, reservation/locks освобождены,
`cleanup.remaining=[]`. Три acceptance Ref, специальный binary и control root удалены;
production Ref/binary/manifest сохранены.

---

### Task 16: Two final agent reviews and live GitFlic/Telegram acceptance

**Files:**
- Modify as review findings require: all files changed by Tasks 1-15
- No commit/push/tag/release without direct user authorization

**Interfaces:**
- Review input: design spec, this checked plan, full worktree diff and fresh verification logs.
- Completion evidence: GitFlic pipeline page shows expected green stages and the owner confirms receipt of the exact Telegram message.

- [x] **Step 1: Request final review round 1 from `gpt-5.6-sol` high**

Reviewer must audit spec coverage, security trust boundaries, crash recovery, Windows/Linux behavior, tests and SPPR adapter. Fix every verified Critical/Important issue one at a time and rerun targeted tests.

- [x] **Step 2: Obtain explicit authorization for required release/commit/push actions**

If the live pipeline requires a new portable release or repository push, stop at this gate and request direct permission naming exact version, repositories, branch and external actions. Do not infer it from implementation approval.

- [x] **Step 3: Install trusted portable binary and trigger GitFlic pipeline**

After authorization, verify archive checksum outside project/handoff, install Linux/Windows binaries administratively, push only reviewed changes and observe the new pipeline without restarting it on observation timeout. Linux `v8-ci 0.1.5` is installed with SHA-256 `96c0b4d30cb6f650d32c73fba341c71737849960d6ad14db1cf5925a2820cae7`; manifest and executable match. SPPR commit `7a269c86` and v8-ci commits through `e2db227` were pushed. Pipeline 389 completed `SUCCESS` with green `bootstrap`, `v8_ci`, `report_publish`, `notify_send` and `cleanup`.

Also run an untrusted/missing-binary negative bootstrap case: it must create no invocation
or resource, start no downstream jobs and leave the GitFlic pipeline failed (not allowed).

- [x] **Step 4: Close live matrix with owner-accepted residual risks**

On `https://gitflic.ru/project/rt-vt/sppr/ci-cd`, verify the selected Linux pipeline has
real green `v8_ci`, `report_publish`, conditional `release`, `notify_send`, `cleanup` jobs;
continuation logs show `GIT_STRATEGY: none`, no clone/fetch, no Git in release, same runner
ID and bounded handoff artifacts. Verify Windows has green `v8_ci`, `report_publish`,
`cleanup` and zero Telegram requests/secret resolution.

Run controlled live cases for producer timeout/cancel, missing handoff, artifact
upload/download failure, malformed `needs` and missing workspace. For every case, prove
cleanup finds the exact run or fails closed, and final GitFlic status matches cumulative
native outcome plus the documented SPPR test-only `1 -> 0` mapping.

Evidence and disposition (2026-09-01): Linux positive lifecycle and supported negative
adapter/continuation cases are recorded in the continuation plan. Windows pipelines 447
and 454 reached real `v8.prepare` but exhausted the SPPR `10m` limit and therefore do not
provide Windows positive evidence; the cause of the Linux/Windows difference is not
established. Artifact upload/download faults were not run because no isolated
administrative harness exists. The owner explicitly stopped further acceptance pipelines
and accepted observation of these cases in production. This closes the work item as
`ACCEPTED WITH RESIDUAL RISKS`, not as a successful result for the omitted cases.

- [x] **Step 5: Remove legacy release publisher only after live API-only evidence**

After checkout-free release continuation proves exact tag/commit/attachment and no Git
command, delete `tools/ci/run-v8-ci-release.sh`,
`tools/ci/publish-snapshot-release.sh` and tests used only by them. Rerun all SPPR contract
tests and the complete v8-ci verification matrix.

Evidence (2026-09-01): branch pipeline 438 proved native `release.publish` with exact
branch Release/attachment identity and retention; tag pipeline 433 proved checkout-free
publication. Legacy wrappers, archive helper, related tests and live wrapper were removed
in SPPR commits `0564a13b` and `3ec2ee0e`; post-delete SPPR contracts passed. The full
v8-ci matrix also passed on Windows.

- [x] **Step 6: Request independent final review round 2 from `gpt-5.6-sol` high**

Give the post-live, post-legacy-removal current state, not the first review transcript. Fix
every verified Critical/Important issue one at a time, rerun targeted and full checks, and
repeat affected live pipelines if code/YAML/policy changed.

Evidence (2026-09-01): independent Sol High scoped re-review of the current post-live
state passed the status corrections in continuation-plan commit `fd64269`. The remaining
live limitations were later accepted by the owner as explicit production risks; the final
status is documented as `ACCEPTED WITH RESIDUAL RISKS`, not unconditional `PASS`.

- [x] **Step 7: Close external publication evidence with accepted notification limit**

Verify one Allure report and both release identities: branch uses
`snapshot-<shortsha>`/`preRelease:true`; tag pipeline preserves exact tag/commit and uses
`preRelease:false`. Attachment name is `sppr-snapshot.cf.zip` or tag-normalized, with exact
size/hash. Verify retention deleted intended old release objects/attachments and recorded
the retained Git-tag list as the known API limitation. Verify Telegram used the agreed
Russian template, icon, counts/durations and archive name/size without SHA-256 or release
URL; infra/cancel cases use diagnostic-only text and create no Allure/release mutation.

Evidence and disposition (2026-09-01): branch/tag Release identities, archive
size/SHA-256, retention and success Telegram delivery are confirmed. Targeted tests cover
diagnostic-only infra/cancel behavior, but GitFlic routing did not deliver those two live
messages. The owner stopped further acceptance runs and accepted this as a residual risk;
the missing live delivery is not represented as verified.

- [x] **Step 8: Obtain owner confirmation of Telegram receipt**

Browser/API evidence can prove Telegram accepted the request, but final user-visible acceptance requires the project owner to confirm the correct message arrived in the intended chat.

Evidence (2026-08-31): the project owner explicitly confirmed receipt of the Telegram
messages in the intended chat.

- [x] **Step 9: Complete the audit with the owner's residual-risk decision**

Map every requirement and acceptance criterion in the design spec plus the user objective to fresh authoritative evidence. Keep the goal active if any stage, notification, permission-gated action or acceptance item is missing.

Final disposition (2026-09-01): the detailed mapping and exact omitted evidence are in
`2026-08-31-staged-ci-final-acceptance.md`. The owner explicitly ended further test runs
and accepted the remaining Windows positive, storage-fault and infra/cancel Telegram
observations for production. No omitted case is labelled successful. Final plan status:
`ACCEPTED WITH RESIDUAL RISKS`.

---

### Task 17: Минимизировать shell-скрипты GitFlic после временной release-проверки

**Files:**
- Modify: `F:/1C/Projects/RT_VT/sppr_gitflic/gitflic-ci_linux.yaml`
- Modify: `F:/1C/Projects/RT_VT/sppr_gitflic/gitflic-ci_windows.yaml`
- Modify: `F:/1C/Projects/RT_VT/sppr_gitflic/tools/ci/tests/test-gitflic-ci.sh`
- Modify: `F:/1C/Projects/RT_VT/sppr_gitflic/tools/ci/tests/test-remote-pipeline.ps1` (Windows/remote contract)

**Interfaces:**
- Consumes: штатные GitFlic variables, административный env и установленный trusted `$V8_CI_BIN`.
- Produces: минимальные job `scripts`, где маршрутизация pipeline и рабочая логика принадлежат `v8-ci`, а YAML оставляет только необходимые границы безопасности, handoff и transport.

**Scope guard:** production-код Rust в репозитории `v8-ci` в этой задаче не переписывается
и не рефакторится. Допустимы только изменения двух SPPR YAML-адаптеров, их контрактных
тестов и временного правила feature-ветки; изменение поведения CLI `v8-ci` возможно только
если тест докажет, что текущий публичный интерфейс не позволяет сократить YAML без потери
безопасности, и тогда это сначала согласуется отдельно.

**Non-goals:** не изменять `src/**`, корневые `tests/**`, `Cargo.*`, `v8ci.yaml`, policy,
schema, handoff-формат или CLI. Если сокращение невозможно существующими командами
`validate`/`run`/`continue`, остановиться и запросить отдельное разрешение, а не расширять
эту задачу до переписывания `v8-ci`.

- [x] **Step 1: Вернуть временное правило feature-ветки**

Удалить `feature/21_component_ci` из всех условий, временно добавленных для release-проверки
(bootstrap routing, `v8_ci`, `release_develop`, `notify_send`, `notify_send_develop`,
`cleanup` и `cleanup_develop`); сохранить release только для `develop` и Git-тегов.
Перед откатом, если временный pipeline ещё выполняется, убедиться, что его cleanup job
создан и имеет корректную `needs`-цепочку: текущая частичная правка уже выявила риск
отсутствия cleanup для feature-ветки. Запустить contract test и проверить diff.

- [x] **Step 2: Зафиксировать ожидаемый минимальный shell-контур тестом**

Расширить contract test проверками, что каждый job вызывает только соответствующую команду `v8-ci`, не содержит inline-ветвления по ref/tag, ручного копирования handoff или project-specific orchestration. Разрешить только загрузку административного env, fail-closed проверки trusted binary и transport handoff.

- [x] **Step 3: Вынести выбор pipeline в GitFlic rules:variables**

Для bootstrap и producer jobs задавать `V8_CI_PIPELINE` через `rules:variables`:
tag → `release`, `develop` → `ci-develop`, остальные ветки → `ci-linux`; убрать дублирующий
`if/elif` из shell. Команда bootstrap должна оставаться эквивалентной:

```yaml
scripts:
  - >-
    set -eu; . "$SPPR_CI_ENV_FILE"; test -x "$V8_CI_BIN";
    "$V8_CI_BIN" --config v8ci.yaml --policy "$V8_CI_POLICY"
    validate --profile "$V8_CI_PROFILE" --pipeline "$V8_CI_PIPELINE"
```

- [x] **Step 4: Упростить continuation jobs до одного вызова**

Сохранить в каждом continuation job ровно один operational invocation `v8-ci continue`
с входным handoff и `--through`; Windows может дополнительно использовать обязательную
оболочку и hydration административного env. Для cleanup сохранить особый exact-indexed
вызов `continue` без handoff/handoff-out и с `artifacts: false`; не переносить в YAML
вычисление run ID, публикацию файлов, checksum или release-имя.

- [x] **Step 5: Синхронно упростить Linux и Windows adapters**

Применить одинаковое правило минимальности к `gitflic-ci_linux.yaml` и `gitflic-ci_windows.yaml`, учитывая различия shell/PowerShell и обязательные административные пути. Не удалять `GIT_STRATEGY: none`, `needs`, artifact lineage или trusted-bootstrap проверки; не переносить secrets/env в YAML variables, artifacts, handoff и не включать xtrace. Windows release/notify stages не добавлять.

- [x] **Step 6: Запустить полную проверку и зафиксировать отдельным commit**

Run: `bash tools/ci/tests/test-gitflic-ci.sh` (через Git Bash на Windows) и
`pwsh -NoProfile -File tools/ci/tests/test-remote-pipeline.ps1`; проверить YAML diff
по allow-list и один обычный branch pipeline. Cargo-проверки к этой задаче не относятся
и не запускаются, пока scope не выходит за пределы SPPR YAML/contract tests.

После зелёной проверки выполнить commit/push отдельно от временного release-прогона и повторно проверить один обычный branch pipeline.
