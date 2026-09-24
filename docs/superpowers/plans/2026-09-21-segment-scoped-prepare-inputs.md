# Segment-Scoped Prepare Inputs Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Не разрешать заново локальные ресурсы `v8.prepare` после передачи запуска в следующий GitFlic job, сохранив их реальное использование и строгую проверку в первоначальном сегменте.

**Architecture:** Внутренний scope `resolve_config_for_segment` расширяется с provider-only до provider- и prepare-runtime входов. Initial `run` передаёт scope, который всегда содержит `Prepare` и потенциальные provider steps до выбранной границы; provider resolution дополнительно пересекает scope с фактическими шагами выбранного pipeline. Continuation передаёт фактические незавершённые built-in шаги, а recovery/cleanup — пустой scope. Один `prepare_in_scope` управляет только `infobase.seed`, `prepare.migration.close_epf` и `prepare.after`.

**Tech Stack:** Rust 2024 (MSRV 1.98), Cargo, serde YAML, tempfile, assert_cmd, существующий fake v8-runner.

**Spec:** `docs/specs/2026-08-29-staged-ci-continuation-cleanup-design.md`

**Deferred:** Exact scoping of standalone pipeline `exec` entries is a separate design problem because current continuation scope contains only `StepKind`; this plan neither changes nor claims to fix that pre-existing behavior.

## Global Constraints

- `continue` не требует checkout для prepare-only входов: seed, migration EPF и `prepare.after` не разрешаются после завершения `Prepare`.
- Полный `resolve_config` и initial scope с `Prepare` сохраняют проверку seed/EPF, интерполяцию и выполнение `prepare.after`.
- Не менять `resolve_locator`, snapshot/handoff format, публичный YAML schema или порядок шагов.
- Не добавлять зависимости, enum/trait или отдельный механизм упаковки checkout-файлов.
- Scoping самостоятельных pipeline `exec` steps не входит в этот bugfix: их точное сопоставление с сегментом требует отдельного exec-aware scope вместо `StepKind`; существующее поведение не менять и не заявлять как исправленное.
- Не менять версию, `CHANGELOG.md`, tag, release, commit или push без отдельного указания владельца.
- Перед реализацией повторно проверить `git status --short` и не затрагивать пользовательские изменения.

## Review Focus

- Initial `run --through v8.test.yaxunit` действительно использует seed, запускает `close_epf` и выполняет `prepare.after`, несмотря на новый scope.
- После удаления checkout report/notify/recovery/cleanup не читают host seed, EPF, after command или их env-переменные.
- File и Server infobase очищают только seed; тип базы, credentials, DBMS и locks сохраняются.
- Local executor с image seed/EPF: post-prepare scope очищает их, а полный/Prepare scope по-прежнему возвращает `ImageLocatorWithLocalExecutor`.
- Initial scope не запрашивает Allure/GitFlic/Telegram provider, отсутствующий в выбранном pipeline, даже если синтетический frontier scope содержит его kind.
- Staged flow после удаления checkout выполняет каждый шаг ровно один раз и успешно доходит до cleanup.

---

### Task 1: Add an end-to-end reproduction that proves prepare ran

**Files:**
- Modify: `tests/fixtures/fake-v8-runner.rs`
- Modify: `tests/e2e_cli.rs:1648`

**Interfaces:**
- Consumes: `fake_runner`, `find_file_option` и тест `five_processes_continue_one_managed_run_without_checkout_or_repeating_steps`.
- Produces: fake-runner support для migration `launch thin` и staged regression с наблюдаемыми seed/EPF/after effects.

- [x] **Step 1: Teach the fake runner only the migration success contract**

До fallback `exit(3)` в `tests/fixtures/fake-v8-runner.rs` добавить:

```rust
if args.windows(2).any(|pair| pair == ["launch", "thin"]) {
    return;
}
```

Общий trace уже записывает argv в `runner-calls.log`; JSON envelope не нужен, потому что migration проверяет process status. Не добавлять поведение реального клиента 1С.

- [x] **Step 2: Strengthen the staged test before production changes**

В setup существующего теста:

1. записать `workspace/seed.1CD` с уникальным содержимым `b"staged-seed"`;
2. создать `workspace/tools/close.epf`;
3. скопировать fake runner в `workspace/tools/after-tool[.exe]`, на Unix сохранить executable bits через `PermissionsExt::set_mode`, и указать его в `prepare.after` с аргументом `exec-probe`;
4. добавить в YAML:

```yaml
infobase:
  type: file
  seed: seed.1CD
prepare:
  migration:
    close_epf: tools/close.epf
  after:
    - command: tools/after-tool
      args: [exec-probe]
```

Имя `after-tool` формировать с `.exe` на Windows. Сразу после первого успешного `run --through v8.test.yaxunit` и до удаления workspace проверить:

```rust
let calls = fs::read_to_string(temp.path().join("runner-calls.log")).unwrap();
assert!(calls.contains("launch thin"), "{calls}");
assert!(calls.contains("--execute") && calls.contains("close.epf"), "{calls}");
assert!(calls.contains("exec-probe"), "{calls}");
let staged = find_file_option(&temp.path().join("state"), "1Cv8.1CD").unwrap();
assert_eq!(fs::read(staged).unwrap(), b"staged-seed");
```

Затем удалить весь `workspace` до первого `continue --through report.publish`. Удалить прежний отдельный `remove_file(v8project.yaml)` и поздний `remove_dir_all(workspace)`; остальные проверки attempt history оставить.

- [x] **Step 3: Run the staged test and verify RED**

Run:

```powershell
cargo test --locked --test e2e_cli five_processes_continue_one_managed_run_without_checkout_or_repeating_steps -- --nocapture
```

Expected: initial prepare assertions PASS, затем первая continuation FAIL с `InvalidHostSeed` для удалённого `seed.1CD` или `close.epf`. Если initial prepare не использовал все три входа, тест считается некорректным и исправляется до production-кода.

---

### Task 2: Scope prepare-only resolution without weakening initial run

**Files:**
- Modify: `src/lib.rs:513`
- Modify: `src/config/validate.rs:18`
- Test: `tests/config.rs:209`

**Interfaces:**
- Consumes: `segment_steps: Option<&[StepKind]>`, initial frontier `StepKind` и уже вычисляемый continuation prefix.
- Produces: `resolution_scope_through(StepKind) -> Vec<StepKind>`, а также внутренние сигнатуры `resolve_infobase(..., prepare_in_scope: bool, ...)` и `resolve_prepare(..., prepare_in_scope: bool, ...)`.

- [x] **Step 1: Add focused failing resolver tests**

В `tests/config.rs` добавить временные YAML fixtures и следующие тесты:

```rust
#[test]
fn post_prepare_segment_skips_prepare_inputs_and_their_environment() {
    let env = TestEnv::new(&[]);
    let raw = load_config(&config_with_env_prepare_inputs(), &env).unwrap();
    let config = resolve_config_for_segment(
        raw,
        Selection { profile: None, pipeline: Some("ci".into()) },
        &[StepKind::ReportPublish],
        &HostPolicy::deny_all(),
    )
    .expect("post-prepare resolution");

    assert!(matches!(
        config.infobase,
        InfobaseConfig::File(ref file) if matches!(file.seed, InfobaseSource::Empty)
    ));
    assert!(config.prepare.migration.close_epf.is_none());
    assert!(config.prepare.after.is_empty());
    assert!(env.reads().is_empty());
}
```

Fixture использует `${PREPARE_SEED}`, `${CLOSE_EPF}` и `prepare.after.env: [AFTER_TOKEN]`; ни одна переменная не входит в deny-all policy. Этот тест обязан доказать, что значения не разрешаются до очистки.

Добавить ещё четыре проверки:

- `[StepKind::Prepare]` с разрешёнными env и существующими файлами сохраняет seed, EPF и after; после удаления seed или EPF возвращает `InvalidHostSeed`;
- post-prepare File и Server fixtures с удалёнными checkout roots возвращают `InfobaseSource::Empty`, при этом Server сохраняет server/user/password/dbms/cluster_auth/databases/locks;
- Local executor с image seed/EPF успешно разрешается для `[ReportPublish]` с `Empty`/`None`, но полный `resolve_config` и `[Prepare]` возвращают `ImageLocatorWithLocalExecutor`;
- scope `&[]` успешно разрешает конфигурацию с удалённым host seed/EPF и очищает `prepare.after` — это контракт export recovery и cleanup.

Добавить `initial_resolution_scope_intersects_providers_with_selected_pipeline`: v2 pipeline `[v8.prepare, v8.make.cf, release.publish, v8.cleanup]` с настроенными Allure, GitFlic и Telegram, но без значений их env secrets, разрешить с scope `[Prepare, ReportPublish]`. В test policy включить имена `GITFLIC_TOKEN` и `TELEGRAM_TOKEN` в `allowed_env`, чтобы отсутствие значения давало `MissingEnv` и фиксировалось в `TestEnv.reads`, а не останавливалось на `EnvNotAllowed`. Проверить, что ни один provider secret не прочитан: Report/Notify отсутствуют в pipeline, а Release отсутствует в текущем scope. Второй вызов со scope `[Prepare, ReleasePublish]` должен завершиться `MissingEnv` для `GITFLIC_TOKEN`, прочитав только его. Это закрепляет lazy contract spec §12 и не позволяет `resolution_scope_through` включить лишний provider.

- [x] **Step 2: Run focused resolver tests and verify RED**

Run:

```powershell
cargo test --locked --test config post_prepare_segment_ -- --nocapture
cargo test --locked --test config prepare_segment_ -- --nocapture
cargo test --locked --test config empty_segment_scope_ -- --nocapture
cargo test --locked --test config initial_resolution_scope_intersects_providers_with_selected_pipeline -- --nocapture
```

Expected: post-prepare/empty-scope cases FAIL на env policy или `InvalidHostSeed`; Prepare cases сохраняют прежнюю строгую семантику.

- [x] **Step 3: Pass a truthful resolution scope from initial run**

В `src/lib.rs` переименовать `provider_scope_through` в `resolution_scope_through` и включить `Prepare` во все initial scopes, поскольку initial `run` начинается с начала pipeline и до изменения уже разрешал prepare config всегда:

```rust
fn resolution_scope_through(kind: config::StepKind) -> Vec<config::StepKind> {
    use config::StepKind::{NotifySend, Prepare, ReleasePublish, ReportPublish};
    match kind {
        Prepare | config::StepKind::Yaxunit | config::StepKind::Va => vec![Prepare],
        ReportPublish | config::StepKind::MakeCf => vec![Prepare, ReportPublish],
        ReleasePublish => vec![Prepare, ReportPublish, ReleasePublish],
        NotifySend | config::StepKind::Cleanup => {
            vec![Prepare, ReportPublish, ReleasePublish, NotifySend]
        }
    }
}
```

Вызов `run_initial_segment_from_cli` на строке с `resolve_config_for_segment` перевести на `resolution_scope_through`. Локальную переменную `provider_scope` в continuation переименовать в `segment_scope`, не меняя её вычисление по незавершённым nodes; `ExportOnly` и cleanup `&[]` не менять.

В `provider_is_required` сохранить full-resolution ветку `None`, а scoped ветку пересечь с выбранным pipeline:

```rust
segment_steps.map_or_else(
    || selected_pipeline_uses(pipelines, selected, kind),
    |steps| steps.contains(&kind) && selected_pipeline_uses(pipelines, selected, kind),
)
```

Это не меняет continuation с фактическим scope и устраняет лишнее чтение provider secrets в initial `release`, `ci` и `ci-linux` pipelines.

- [x] **Step 4: Implement one prepare scope guard in the resolver**

Переименовать private helper `resolve_config_with_provider_scope` в `resolve_config_with_segment_scope` и вычислить в нём:

```rust
let prepare_in_scope = segment_steps.is_none_or(|steps| steps.contains(&StepKind::Prepare));
```

Передать bool в `resolve_infobase` и `resolve_prepare`. В File/Server ветках вне scope использовать `InfobaseSource::Empty`; внутри scope оставить `resolve_seed`, `ServerSeedMustBeDump` и `reject_local_image_seed`. Server credentials/DBMS/locks разрешать всегда.

В `resolve_prepare` всегда парсить timeout и сохранять `use_hw_licenses`, но runtime-поля формировать так:

```rust
close_epf: if prepare_in_scope {
    raw.migration.close_epf.as_ref()
        .map(|value| resolve_locator(value, source_dir, env, policy))
        .transpose()?
} else {
    None
},
after: if prepare_in_scope {
    raw.after.iter()
        .map(|value| resolve_exec(value, source_dir, env, policy, redactions))
        .collect::<Result<_, _>>()?
} else {
    Vec::new()
},
```

Обновить doc comment `resolve_config_for_segment`: scope относится к provider и prepare-only runtime inputs. Не менять `resolve_locator` и публичные типы.

- [x] **Step 5: Run focused tests and the staged regression GREEN**

Run:

```powershell
cargo test --locked --test config post_prepare_segment_ -- --nocapture
cargo test --locked --test config prepare_segment_ -- --nocapture
cargo test --locked --test config empty_segment_scope_ -- --nocapture
cargo test --locked --test config initial_resolution_scope_intersects_providers_with_selected_pipeline -- --nocapture
cargo test --locked --test config accepts_only_absolute_image_seed_and_rejects_it_for_local_executor -- --nocapture
cargo test --locked --test e2e_cli five_processes_continue_one_managed_run_without_checkout_or_repeating_steps -- --nocapture
```

Expected: все тесты PASS; trace доказывает initial seed/EPF/after execution, а все continuation проходят без checkout.

- [x] **Step 6: Run the complete local quality gate**

Run:

```powershell
cargo fmt --all -- --check
cargo clippy --locked --all-targets --all-features -- -D warnings
cargo test --locked --all-targets --all-features
git diff --check
```

Expected: все команды PASS. Не изменять version/changelog и не создавать commit.
