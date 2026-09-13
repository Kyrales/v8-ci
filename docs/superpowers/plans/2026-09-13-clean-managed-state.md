# Clean Managed State Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Добавить безопасную команду `v8-ci clean` для удаления завершённой истории managed state старше заданного возраста и использовать её в retention timer на homelander.

**Architecture:** CLI вычисляет абсолютный retention cutoff и передаёт его в новый административный метод `RunStore`, который без фиксированного лимита обходит только policy-approved managed roots, берёт существующий run lease и удаляет только terminal/non-retained run с подтверждённо пустым cleanup outcome. Systemd остаётся простым планировщиком и дважды в сутки вызывает тот же публичный CLI-контракт, который доступен оператору вручную.

**Tech Stack:** Rust 1.98, clap 4, serde/serde_json, cap-std/fs2, существующая модель `RunStore`, systemd на homelander.

**Spec:** `docs/superpowers/specs/2026-09-13-clean-managed-state-design.md`

## Global Constraints

- Версия выпуска уже задана владельцем проекта как `0.1.9`; не менять её.
- Не добавлять зависимости: использовать стандартную библиотеку и существующие `cap-std`/`fs2`.
- `clean` по умолчанию использует `24h`, все policy-managed roots и реальное удаление; `--dry-run` не изменяет run и index.
- Никогда автоматически не удалять running, cleanup-pending, terminalizing или terminal-retained run.
- Сохранять существующую trust boundary `RunLease`: managed roots доступны для записи только кооперирующимся процессам v8-ci; не добавлять quarantine-протокол от произвольного same-user writer.
- Не создавать commit, tag, push или GitHub Release без отдельного прямого указания пользователя.
- Любая мутация homelander требует отдельного точного плана и подтверждения согласно skills `docker` и `releasing-v8-ci`.

---

### Task 1: Public CLI contract

**Files:**
- Modify: `src/cli.rs`
- Modify: `src/lib.rs`
- Test: `tests/cli.rs`

**Interfaces:**
- Consumes: существующий `config::parse_duration(&str) -> Result<Duration, ConfigError>`.
- Produces: `Command::Clean { older_than: Duration, root_id: Option<String>, dry_run: bool }` и раннюю маршрутизацию административной команды без загрузки `v8ci.yaml`.

- [x] **Step 1: Write failing CLI tests**

Добавить в `tests/cli.rs` проверки наблюдаемого контракта:

```rust
#[test]
fn clean_exposes_safe_defaults_and_admin_options() {
    let output = Command::cargo_bin("v8-ci")
        .unwrap()
        .args(["clean", "--help"])
        .output()
        .expect("clean help");
    assert!(output.status.success());
    let help = String::from_utf8_lossy(&output.stdout);
    for expected in ["--older-than", "24h", "--root-id", "--dry-run"] {
        assert!(help.contains(expected), "missing {expected} in {help}");
    }
}

#[test]
fn clean_rejects_zero_or_unsupported_duration() {
    for value in ["0h", "1d", "forever"] {
        Command::cargo_bin("v8-ci")
            .unwrap()
            .args(["clean", "--older-than", value])
            .assert()
            .failure()
            .code(2);
    }
}
```

Также добавить `clean` в `exposes_public_commands`. Эти тесты ловят отсутствие
команды, опасный нулевой retention и расхождение help/default с договорённым CLI.

- [x] **Step 2: Run the CLI tests and verify RED**

Run:

```powershell
cargo test --locked --test cli clean -- --nocapture
```

Expected: FAIL, потому что subcommand `clean` ещё не существует.

- [x] **Step 3: Add the minimal clap variant and parser**

В `src/cli.rs` добавить вариант:

```rust
Clean {
    #[arg(long, default_value = "24h", value_parser = parse_positive_duration)]
    older_than: std::time::Duration,
    #[arg(long)]
    root_id: Option<String>,
    #[arg(long)]
    dry_run: bool,
},
```

`parse_positive_duration` вызывает `crate::config::parse_duration`, преобразует
ошибку в строку и отклоняет `Duration::ZERO`. В `src/lib.rs` временно направить
`Command::Clean` в отдельную `clean_managed_state(...)`, возвращающую понятную
ошибку unavailable до реализации Task 2; во всех исчерпывающих match добавить
`Clean` рядом с `Cleanup`, чтобы команда не требовала project config.

- [x] **Step 4: Run CLI tests and verify GREEN**

Run:

```powershell
cargo test --locked --test cli -- --nocapture
```

Expected: PASS для CLI parsing/help; вызов без policy может завершаться deny-all
ошибкой, но clap должен принять валидные параметры.

---

### Task 2: Safe managed-state pruning

**Files:**
- Modify: `src/run_store.rs`
- Test: `tests/continuation.rs`

**Interfaces:**
- Consumes: `ContinuationPolicy`, `RunLifecycle`, `StepState`, `RunLease`, `RunIdentity`, `.index/<run-id>.json`.
- Produces: `CleanOptions { completed_before_unix_ms: u128, root_id: Option<String>, dry_run: bool }`, `CleanAction { root_id, run_id, candidate_logical_bytes, outcome }`, `CleanReport { examined, removed, skipped, failed, candidate_logical_bytes, removed_logical_bytes, actions }`, `RunStore::clean_managed(&ContinuationPolicy, &CleanOptions) -> Result<CleanReport, RunStoreError>`.

- [x] **Step 1: Add a real managed-run fixture and failing success-path test**

В `tests/continuation.rs` переиспользовать существующие `policy`, `CiContext`,
`RunStore::create_invocation` и `bind_plan` helpers. Создать terminal/non-retained run,
перевести `v8.cleanup` по легальным переходам `Ready -> Running -> Succeeded`,
завершить store, затем в `run.json` выставить hand-derived старые
`started_unix_ms`/`duration_ms`. Добавить файл `results/report.bin` с известным
размером и проверить:

```rust
let report = RunStore::clean_managed(
    policy.continuation(),
    &CleanOptions {
        completed_before_unix_ms: 1_000_000,
        root_id: Some("default".to_owned()),
        dry_run: false,
    },
).expect("clean old terminal run");
assert_eq!(report.removed, 1);
assert!(report.removed_logical_bytes >= 7);
assert!(!run_root.exists());
assert!(!index_file.exists());
```

Тест ловит реализацию, которая удаляет только index, только payloads либо ничего.

- [x] **Step 2: Run the success-path test and verify RED**

Run:

```powershell
cargo test --locked --test continuation clean_removes_old_terminal_run_and_index -- --nocapture
```

Expected: compile failure, потому что `CleanOptions` и `clean_managed` отсутствуют.

- [x] **Step 3: Implement bounded enumeration and eligibility**

В `src/run_store.rs` добавить только необходимые публичные DTO и метод. Метод:

1. валидирует continuation policy и optional `root_id`;
2. требует enabled policy; отсутствие `--policy`, disabled continuation или unknown
   `root_id` возвращает config error, а не пустой success;
3. без фиксированного лимита обходит project, pipeline и run entries через `read_dir`, чтобы история
   больше 1024 pipeline/run’ов оставалась очищаемой;
4. принимает только UUID run directory и обычные директории без symlink/reparse;
5. получает `RunLease` из sibling `.leases` без ожидания;
6. читает `run.json` и `identity.json` через pinned directory;
7. требует `RunLifecycle::Terminal { retained: false, .. }`, существующий cleanup
   outcome, пустые `database_payloads` и `cleanup.remaining`;
8. требует положительный `started_unix_ms`, непросроченное сложение с
   `duration_ms` и completion строго раньше `completed_before_unix_ms`;
9. сначала сравнивает index и identity как исходные `serde_json::Value`, затем строго
   декодирует identity и проверяет `runner_instance_id`, UUID, pipeline directory и
   SHA-256 project directory; отсутствие index допускает только для уже доказанно
   eligible run после прерванной предыдущей очистки;
10. в dry-run возвращает `CleanAction` и `candidate_bytes`; иначе считает размер
    no-follow обходом, сначала удаляет проверенный index, затем удаляет run
    confined-операцией. Повторный запуск завершает удаление eligible orphan run без
    index; index без run автоматически не удаляется;
11. после drop lease удаляет точный `<run-id>.lock`, затем best-effort/no-follow
    удаляет только пустые `.leases`, `.index`, pipeline и project directories.

Никакого Docker API, фонового reconciliation или
настроек retention в policy не добавлять.

- [x] **Step 4: Run the success-path test and verify GREEN**

Run:

```powershell
cargo test --locked --test continuation clean_removes_old_terminal_run_and_index -- --nocapture
```

Expected: PASS.

- [x] **Step 5: Add focused safety and recovery tests**

Итоговый минимальный набор отдельных regression-тестов:

```rust
#[test]
fn clean_dry_run_reports_without_deleting() { /* old eligible run remains */ }

#[test]
fn clean_uses_a_strict_completion_time_boundary() { /* exact boundary remains */ }

#[test]
fn clean_keeps_cleanup_pending_run() { /* pending remains */ }

#[test]
fn clean_keeps_retained_run() { /* retained remains */ }

#[test]
fn clean_skips_run_with_active_lease() { /* live store remains */ }

#[test]
fn clean_rejects_unknown_root_id() { /* exact config error */ }

#[test]
fn clean_keeps_run_when_index_does_not_match_identity() { /* run remains */ }

#[test]
fn clean_finishes_an_eligible_run_after_its_index_was_removed() { /* run is removed */ }

#[test]
fn clean_handles_more_than_1024_pipeline_directories() { /* eligible run is removed */ }

#[test]
fn clean_recovers_missing_leases_without_removing_metadata_for_a_kept_run() { /* safe recovery */ }

#[test]
fn clean_keeps_run_with_unknown_identity_fields() { /* strict identity */ }
```

No-follow/confined primitives остаются общими с существующей очисткой и покрыты
имеющимися Unix/Windows symlink/junction тестами проекта. Отдельный quarantine или
replacement-протокол не добавляется, поскольку он выходит за явно принятую trust
boundary кооперирующихся процессов.

- [x] **Step 6: Complete the minimal implementation and run focused GREEN**

Run:

```powershell
cargo test --locked --test continuation clean_ -- --nocapture
```

Expected: все clean-тесты PASS; никаких новых зависимостей.

---

### Task 3: Command execution, operator output, docs and changelog

**Files:**
- Modify: `src/lib.rs`
- Modify: `docs/operations.md`
- Modify: `README.md`
- Modify: `CHANGELOG.md`
- Test: `tests/e2e_cli.rs`

**Interfaces:**
- Consumes: `Command::Clean`, `CleanOptions`, `CleanReport`.
- Produces: работающий `v8-ci clean`, стабильная итоговая строка для journal и документация ручного/планового запуска.

- [x] **Step 1: Write a failing end-to-end CLI test**

В `tests/e2e_cli.rs` создать временные policy/state/tools roots тем же helper,
который уже используется staged CLI tests, подготовить один eligible run и вызвать
реальный бинарник:

```rust
Command::cargo_bin("v8-ci")
    .unwrap()
    .args([
        "--policy", policy_path.to_str().unwrap(),
        "clean", "--older-than", "24h",
    ])
    .assert()
    .success()
    .stderr(predicate::str::contains("removed=1"));
```

Если проект не использует `predicates` напрямую, проверить `output.stderr` обычным
`String::from_utf8_lossy`, не добавляя dependency. Тест ловит не подключённый
handler и отсутствие операторского итога.

- [x] **Step 2: Run the e2e test and verify RED**

Run:

```powershell
cargo test --locked --test e2e_cli clean_command_prunes_managed_state -- --nocapture
```

Expected: FAIL на временном unavailable handler либо отсутствии summary.

- [x] **Step 3: Wire the command and concise progress output**

`clean_managed_state` явно требует supplied/enabled policy, вычисляет
`completed_before_unix_ms = now - older_than` и вызывает `RunStore::clean_managed`.
Для каждого удалённого или
dry-run кандидата выводится безопасный run UUID/root ID, затем одна итоговая строка:

```text
[v8-ci] [INFO] Clean finished: examined=N removed=N skipped=N failed=N candidate_logical_bytes=N removed_logical_bytes=N dry_run=false
```

Cutoff вычисляется через `checked_sub`; retention больше текущего Unix-времени даёт
config error. Добавить CLI/e2e тест с синтаксически валидным огромным retention.
Если `failed > 0`, вернуть `AppExitCode::Infra`; иначе `Success`. Отдельный e2e тест
должен подтвердить, что запуск без `--policy` и с disabled continuation завершается
config error, а не пустым success. Не загружать
`v8ci.yaml`, CI env, runner executor или внешние интеграции.

- [x] **Step 4: Run focused CLI tests and verify GREEN**

Run:

```powershell
cargo test --locked --test cli --test e2e_cli clean -- --nocapture
```

Expected: PASS.

- [x] **Step 5: Document only the operator-visible behavior**

В `docs/operations.md` добавить раздел с четырьмя командами из spec, критериями
безопасного удаления и рекомендацией systemd. В `README.md` добавить одну короткую
ссылку/команду рядом с operational commands.

После того как код и тесты подтверждают поведение, повторно применить проектный
skill `maintaining-changelog`, сверить фактическую версию и добавить в начало
`CHANGELOG.md` секцию версии, уже заданной владельцем:

```markdown
## [0.1.9] - 2026-09-13

### Очистка истории запусков

- Добавлена команда `v8-ci clean`, которая удаляет завершённые запуски старше суток
  из управляемого хранилища, освобождая место и не затрагивая активные,
  незавершённые или явно сохранённые запуски.
- Перед удалением можно выполнить `v8-ci clean --dry-run`, а срок хранения и
  конкретное хранилище выбрать параметрами `--older-than` и `--root-id`.
```

- [x] **Step 6: Verify formatting and focused behavior**

Run:

```powershell
cargo fmt --all -- --check
cargo test --locked --test cli --test continuation --test e2e_cli clean -- --nocapture
git diff --check
```

Expected: PASS with no warnings or whitespace errors.

---

### Task 4: Full verification and independent implementation reviews

**Files:**
- Review only: all changed files

**Interfaces:**
- Consumes: completed Tasks 1-3.
- Produces: verified release candidate for `0.1.9` with two addressed `gpt-5.6-sol` high review rounds.

- [x] **Step 1: Run the complete local quality gate**

Run:

```powershell
cargo fmt --all -- --check
cargo clippy --locked --all-targets --all-features -- -D warnings
cargo test --locked --all-targets --all-features
git diff --check
```

Expected: PASS. Если Windows system test не может создать reparse point с OS error
1314, отдельно подтвердить все clean-тесты и явно зафиксировать ограничение; другие
ошибки не принимать.

- [x] **Step 2: Run first `gpt-5.6-sol` high code review**

Reviewer проверяет соответствие spec, безопасность удаления, race/lease/index
порядок, тестовые пробелы и YAGNI. Проверить каждое замечание по коду, исправлять
только подтверждённые проблемы через новый RED/GREEN цикл.

- [x] **Step 3: Re-run the complete quality gate**

Повторить команды Step 1 и получить PASS после исправлений.

- [x] **Step 4: Run second fresh `gpt-5.6-sol` high code review**

Новый reviewer повторно проверяет весь итоговый diff и отдельно ищет регрессии после
первого раунда. Исправить подтверждённые замечания через RED/GREEN и снова выполнить
Step 1.

---

### Task 5: Install release build and activate timer on homelander

**Files:**
- Create on server after approval: `/etc/systemd/system/v8-ci-state-retention.service`
- Create on server after approval: `/etc/systemd/system/v8-ci-state-retention.timer`
- Replace on server after backup: `/srv/gitflic-runner/tools/v8-ci`

**Interfaces:**
- Consumes: locally verified Linux release binary `v8-ci 0.1.9`, actual homelander policy path and existing Runner deployment.
- Produces: installed release binary and twice-daily systemd invocation of `v8-ci clean`.

- [x] **Step 1: Build and verify a Linux release artifact without publishing**

Использовать существующий `build-release.ps1`/portable build path для Linux target,
не создавать tag или GitHub Release. Проверить SHA-256, archive listing и точный
вывод извлечённого бинарника `v8-ci 0.1.9`.

- [x] **Step 2: Perform read-only homelander discovery**

По актуальному docker registry полным Plink-вызовом проверить фактические binary,
manifest, policy path, systemd unit name collisions, Runner status, отсутствие
активной job/process и свободные backup names. Не читать содержимое secret env.

- [x] **Step 3: Present exact mutation plan and obtain separate confirmation**

Показать полный локальный PowerShell Plink-вызов. План обязан остановить Runner,
создать уникальный backup binary/manifest, установить trap rollback, заменить только
release binary/необходимый manifest, проверить `v8-ci 0.1.9`, установить service/timer
с `OnCalendar=*-*-* 03,15:15:00`, выполнить daemon-reload и запустить Runner.

- [x] **Step 4: Install only after confirmation and verify services**

После разрешения выполнить ровно утверждённый план. Read-only проверкой подтвердить
версию/hash/permissions, running/health/start logs Runner и timer next trigger.

- [x] **Step 5: Run production dry-run then real clean under a second deletion confirmation**

Сначала выполнить `v8-ci --policy <actual> clean --dry-run` и показать точные counts,
bytes и lifecycle breakdown. Поскольку следующий запуск необратимо удаляет результаты,
показать точную Plink-команду и запросить отдельное подтверждение. После подтверждения
выполнить `clean`, затем повторить dry-run, `du -sh /srv/gitflic-runner/state/v8-ci`,
`df -h /`, проверить сохранность pending/retained run и работоспособность Runner.
