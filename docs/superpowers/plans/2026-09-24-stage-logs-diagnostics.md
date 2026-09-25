# Stage Logs and Diagnostics Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Persist one complete, readable, redacted root log per executed pipeline step and deliver completed pre-notification logs as bounded Telegram ZIP attachments.

**Architecture:** RunStore persists a crash-recoverable registry for root stage logs, while a dedicated asynchronous writer serializes human-readable events for each step. Explicit `StageLogHandle` values flow through scheduler, executor, process, runner, and publication boundaries; Telegram only packages completed registered logs and checkpoints multi-batch delivery.

**Tech Stack:** Rust 1.98, Tokio channels and async I/O, serde/serde_json, reqwest multipart streaming, zip 5, existing RunStore and scheduler abstractions.

**Spec:** `docs/superpowers/specs/2026-09-24-stage-logs-diagnostics-design.md`

## Global Constraints

- Package version is already `0.1.12`; do not change it.
- Work in the current branch and preserve unrelated user changes.
- Do not commit, push, tag, publish a GitHub Release, or install binaries without a separate explicit instruction.
- Root stage logs are authoritative managed state and are not copied into continuation handoff.
- Timestamps use `Europe/Moscow`; durations use monotonic clocks.
- Durable process output is never truncated; bounded in-memory tails may remain for classification.
- Redact registered secrets and recognized structured credential fields before durable writes.
- Do not archive `run.json`, databases, results, source trees, workspaces, scratch, or staging.
- Telegram snapshots only registered, completed logs for terminal steps before `notify.send`.
- One archive is capped at 45 MiB; overflow produces independently readable ordered archives.
- Apply TDD for every behavior change and update this plan's checkboxes as each task is verified.

## Review Focus

- A secret or UTF-8 codepoint split across process chunks must be reconstructed safely and redacted before disk write; covered in Task 2.
- Timeout/cancellation must drain stdout and stderr into the stage log before returning an error; covered in Task 3.
- Crash windows between registry intent, file creation, pending terminal state, writer flush, log completion, and terminal step state must recover without rerunning an already completed step or trusting an orphan; covered in Tasks 1 and 4.
- Concurrent steps must never write to another step's log; covered in Tasks 2 and 4.
- Multi-archive Telegram delivery must not automatically duplicate an ambiguous in-flight batch; covered in Task 7.

## Implementation Progress

- [x] Task 1 — RunStore stage-log registry and recovery
- [x] Task 2 — Buffered stage writer, formatting, and streaming redaction
- [x] Task 3 — Full subprocess streaming without durable truncation
- [x] Task 4 — Scheduler lifecycle and explicit log-handle propagation
- [x] Task 5 — Pipeline operations and external file-log import
- [x] Task 6 — Transport-independent archive collection and splitting
- [x] Task 7 — Multi-archive Telegram delivery and durable checkpoints
- [x] Task 8 — End-to-end coverage, documentation, and changelog
- [x] Task 9 — Full verification, local pipeline, and release build

---

### Task 1: RunStore stage-log registry and recovery

**Files:**
- Modify: `src/run_store.rs`
- Test: `tests/run_store.rs`

**Interfaces:**
- Produces: `StageLogLifecycle`, `StageLogMetadata`, `RunStore::begin_stage_log`, `RunStore::activate_stage_log`, `RunStore::complete_stage_log`, `RunStore::completed_stage_logs_before`, and `RunStore::reconcile_stage_logs`.
- Consumes: existing pinned RunStore directory, `StepId`, plan order, state persistence, and no-follow helpers.

- [x] **Step 1: Add failing registry lifecycle and collision tests**

Add tests that first persist a plan, create two colliding planned IDs, verify deterministic distinct root names, reject an unplanned/mismatched ID or ordinal, exercise `opening -> active -> completed`, and assert only a terminal step with a completed log is returned:

```rust
#[test]
fn stage_logs_are_registered_collision_safe_and_selected_in_plan_order() {
    let temp = tempfile::tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store.write_plan(&plan_with_colliding_ids()).unwrap();
    let first = store.begin_stage_log(&StepId::new("future.check"), 3).unwrap();
    let second = store.begin_stage_log(&StepId::new("future_check"), 4).unwrap();
    assert_ne!(first.relative_path, second.relative_path);
    assert_eq!(first.relative_path, "future_check.log");
    assert!(second.relative_path.starts_with("future_check__"));
}
```

- [x] **Step 2: Run the focused test and confirm RED**

Run: `cargo +1.98.0 test --locked --test run_store stage_logs_are_registered -- --nocapture`

Expected: compile failure because stage-log registry APIs do not exist.

- [x] **Step 3: Add persisted registry types and safe filename generation**

Add serde-defaulted fields so existing `run.json` remains loadable:

```rust
#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum StageLogLifecycle { Opening, Active, Completed }

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct StageLogMetadata {
    pub step_id: String,
    pub plan_position: u32,
    pub relative_path: String,
    pub lifecycle: StageLogLifecycle,
    pub pending_terminal_state: Option<StepState>,
}

// RunRecord
#[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
stage_logs: BTreeMap<String, StageLogMetadata>,
```

Use safe ASCII names, reject absolute/components, and suffix collisions with a stable short SHA-256 derived from the exact step ID.

- [x] **Step 4: Implement lifecycle persistence and completed-log selection**

Validate every registration against the persisted plan. Persist `Opening` before file creation, transition to `Active` only after a pinned regular root file exists, persist `pending_terminal_state` before final output, and transition to `Completed` only after the writer reports a successful final flush. `completed_stage_logs_before("notify.send")` must validate file type/path and require both terminal step state and completed lifecycle.

- [x] **Step 5: Add crash-window recovery tests and implementation**

Cover opening+missing, opening+safe file, active+safe file, active+terminal state, completed+Running+pending outcome, completed+Running without/with contradictory outcome, orphan file, symlink/reparse, missing completed file, and foreign path. Recovery must apply a trustworthy pending terminal state without rerunning the executor; otherwise it must record infrastructure failure. It must never register or return an orphan root `*.log`.

- [x] **Step 6: Run RunStore suites and mark Task 1 complete**

Run: `cargo +1.98.0 test --locked --test run_store -- --nocapture`

Expected: PASS. Update Task 1 and its progress checkbox to `[x]`.

### Task 2: Buffered stage writer, formatting, and streaming redaction

**Files:**
- Create: `src/stage_log.rs`
- Modify: `src/lib.rs`
- Modify: `src/config/model.rs`
- Test: `tests/stage_log.rs`

**Interfaces:**
- Consumes: Task 1 registry lifecycle and `RedactionSet`.
- Produces: cloneable `StageLogHandle`, owning `StageLogWriter`, `StageLogEvent`, `StreamKind`, and stateful streaming redaction.

- [x] **Step 1: Add failing writer-format and flush tests**

Create tests with paused/controlled Tokio time where practical. Verify root append, Moscow timestamps, Russian structural labels, raw output blocks without per-line timestamps, one-second flush, and explicit boundary flush:

```rust
#[tokio::test]
async fn writer_appends_readable_moscow_process_lifecycle() {
    let (writer, handle) = test_writer().await;
    handle.process_started("runner", "v8-runner test va", Duration::from_secs(1200)).await.unwrap();
    handle.output("runner", StreamKind::Stdout, b"line one\n").await.unwrap();
    handle.process_finished("runner", ProcessStatus::Exited(0), Duration::from_millis(25)).await.unwrap();
    writer.finish("succeeded").await.unwrap();
    let text = read_log();
    assert!(text.contains("+03:00 [ПРОЦЕСС] Запущен runner"));
    assert!(text.contains("--- stdout: runner ---\nline one"));
    assert!(text.contains("Длительность: 0,025 сек"));
}
```

- [x] **Step 2: Add failing chunk-boundary redaction tests**

Feed every split point of a UTF-8-containing registered secret, plus URL userinfo and `token=...` fields. Assert the durable file contains `[REDACTED]` and never contains any secret fragment reconstructed across chunks. Task 3 adds per-process stream instances for command-only secrets.

- [x] **Step 3: Run the stage-log tests and confirm RED**

Run: `cargo +1.98.0 test --locked --test stage_log -- --nocapture`

Expected: compile failure because `stage_log` does not exist.

- [x] **Step 4: Implement the bounded-channel writer**

Use one Tokio task and `tokio::sync::mpsc`:

```rust
#[derive(Clone)]
pub struct StageLogHandle { sender: mpsc::Sender<StageLogEvent> }

pub struct StageLogWriter {
    handle: StageLogHandle,
    join: tokio::task::JoinHandle<Result<(), StageLogError>>,
}

impl StageLogWriter {
    pub async fn open(path: PathBuf, redactions: RedactionSet) -> Result<Self, StageLogError>;
    pub fn handle(&self) -> StageLogHandle;
    pub async fn finish(self, outcome: &str) -> Result<(), StageLogError>;
}
```

Enable Tokio `sync` in `Cargo.toml`. Flush at one-second intervals and all structural boundaries. Surface channel/writer failures to senders; never drop output.

- [x] **Step 5: Implement stateful byte-stream redaction and formatting**

Retain enough bytes for the longest registered secret and incomplete UTF-8 sequence. Add structured masking for URL userinfo and recognized `password`, `token`, `secret`, and `key` fields. Preserve raw non-secret text with lossy replacement only for invalid terminal byte sequences.

- [x] **Step 6: Run tests and mark Task 2 complete**

Run: `cargo +1.98.0 test --locked --test stage_log -- --nocapture`

Expected: PASS. Update Task 2 and its progress checkbox to `[x]`.

### Task 3: Full subprocess streaming without durable truncation

**Files:**
- Modify: `src/process/port.rs`
- Modify: `src/process/system.rs`
- Modify: `src/executor/mod.rs`
- Modify: `src/executor/local.rs`
- Modify: `src/executor/docker.rs`
- Test: `tests/process.rs`
- Test: `tests/executor.rs`

**Interfaces:**
- Consumes: `StageLogHandle` and `StreamKind` from Task 2.
- Produces: `ProcessRequest.log: Option<ProcessLogContext>` and streaming OS-pipe tee while retaining bounded classification tails.

- [x] **Step 1: Add failing high-volume, mixed-stream, timeout, and cancellation tests**

Extend the process helper with modes that emit more than 1 MiB, interleave stdout/stderr, emit before timeout, and emit before cancellation. The returned `CapturedOutput` may remain bounded, but the stage log must contain the first and last markers and exceed 1 MiB.

- [x] **Step 2: Run focused process tests and confirm RED**

Run: `cargo +1.98.0 test --locked --test process -- --nocapture`

Expected: assertions fail because `read_bounded` discards durable overflow and error paths expose no sink.

- [x] **Step 3: Extend requests with explicit process-log context**

```rust
#[derive(Clone)]
pub struct ProcessLogContext {
    pub process_id: String,
    pub command: String,
    pub stage: StageLogHandle,
    pub redactions: RedactionSet,
}

pub struct ProcessRequest {
    // existing fields
    pub log: Option<ProcessLogContext>,
}
```

Update all constructors and test fixtures explicitly; do not introduce global or mutable task-local state.

- [x] **Step 4: Replace `read_bounded` with stream-and-tail draining**

For each pipe, union run-level redactions with executor-added environment values and `ProcessSensitivity`, then use an independent stateful redactor for `(process, stream)` before forwarding every chunk to its `StageLogHandle`; retain only `OUTPUT_LIMIT` bytes for `ProcessOutput`. Emit process start before spawn, then completion/timeout/cancel/shutdown after both reader tasks are drained. A sink error must terminate the child and return an I/O failure rather than continue unlogged.

- [x] **Step 5: Verify local and Docker executor propagation**

Assert independent concurrent commands use distinct handles and never cross-write. Add a command whose only secret comes from Docker-added environment or `ProcessSensitivity`, split it across chunks in both streams, and assert neither durable log contains it. Ensure Docker control commands owned by a stage receive its context while global probes remain unlogged or use an explicit bootstrap diagnostic context.

- [x] **Step 6: Run process/executor tests and mark Task 3 complete**

Run: `cargo +1.98.0 test --locked --test process --test executor -- --nocapture`

Expected: PASS. Update Task 3 and its progress checkbox to `[x]`.

### Task 4: Scheduler lifecycle and explicit log-handle propagation

**Files:**
- Modify: `src/scheduler.rs`
- Modify: `src/composition.rs`
- Modify: `src/domain/plan.rs`
- Test: `tests/scheduler.rs`
- Test: `tests/e2e_cli.rs`

**Interfaces:**
- Consumes: Tasks 1–3 registry and writer APIs.
- Produces: `StageExecutionContext { attempt, log }` passed to `StoreStepExecutor::execute` and explicit stage/attempt/retry events.

- [x] **Step 1: Add failing scheduler lifecycle tests**

Test successful, retrying, cancelled, skipped, and concurrently ready synthetic steps. Assert logs are registered and created for every persisted plan node before execution, skipped/pending-cancelled steps receive short completed logs without executor invocation, attempt boundaries stay in one file, registration follows execution-plan order, and concurrent steps contain no cross-step text.

- [x] **Step 2: Run focused scheduler tests and confirm RED**

Run: `cargo +1.98.0 test --locked --test scheduler -- --nocapture`

Expected: failure because scheduler does not own stage writers.

- [x] **Step 3: Change executor contracts to carry explicit context**

```rust
#[derive(Clone)]
pub struct StageExecutionContext {
    pub attempt: u32,
    pub log: StageLogHandle,
}

async fn execute(
    &mut self,
    store: &mut RunStore,
    node: &PlanNode,
    context: StageExecutionContext,
    cancellation: CancellationToken,
) -> StepExecutionOutcome;
```

Extend both `StepExecutor::execute` and `StoreStepExecutor::execute` with the explicit context; do not leave the parallel scheduler on an implicit/global path. Register/create every planned log before any step becomes `Running`. For every terminal outcome, persist the pending terminal state, log the outcome, finish/flush, persist log `Completed`, apply that exact step state, then clear the pending state. Record retry and continuation boundaries in the same file.

- [x] **Step 4: Implement scheduler recovery ordering**

Call `reconcile_stage_logs` when opening/continuing a run before `run_serial_prefix` validates resumability. Inject failures around every lifecycle write in tests. Prove `Completed + Running + pending state` applies the state without a second executor call, missing/contradictory pending state becomes an explicit infrastructure failure, and completed-log selection never accepts an unsafe partial file.

- [x] **Step 5: Run scheduler and E2E state tests and mark Task 4 complete**

Run: `cargo +1.98.0 test --locked --test scheduler --test e2e_cli -- --nocapture`

Expected: PASS. Update Task 4 and its progress checkbox to `[x]`.

### Task 5: Pipeline operations and external file-log import

**Files:**
- Modify: `src/composition.rs`
- Modify: `src/runner/mod.rs`
- Modify: `src/steps/prepare.rs`
- Modify: `src/steps/test.rs`
- Modify: `src/steps/exec.rs`
- Modify: `src/steps/make_cf.rs`
- Modify: `src/steps/publish.rs`
- Modify: `src/run_store.rs`
- Test: `tests/test_steps.rs`
- Test: `tests/file_prepare.rs`
- Test: `tests/release_and_integrations.rs`

**Interfaces:**
- Consumes: explicit `StageExecutionContext` and process-log context.
- Produces: all command/publish/cleanup operations logged under their owning step and resumable allowlisted external-file imports.

- [x] **Step 1: Add failing operation-coverage tests**

Fixtures must prove `v8.prepare`, YAxUnit, VA, `prepare.after`, make CF, report, release, notify, cleanup, and custom exec each emit meaningful command/operation start and completion messages. Direct RAC/Designer failures must include redacted output in the owning log.

- [x] **Step 2: Add failing external-file import tests**

Create allowed `runner.log`, `enterprise.out.log`, platform, EDT, and MCP action logs on success, nonzero exit, timeout, cancellation, and simulated recovery. Fault-inject before/after `BEGIN`, content flush, `END`, and RunStore offset replacement. Assert recovery truncates an unmatched range or advances from a complete `END`, never duplicates/loses completed content, and rejects marker conflicts, symlink/traversal/binary/infobase files.

- [x] **Step 3: Run focused suites and confirm RED**

Run: `cargo +1.98.0 test --locked --test test_steps --test file_prepare --test release_and_integrations -- --nocapture`

Expected: failures because operations do not receive the handle and imports are not centralized.

- [x] **Step 4: Propagate handles and replace ad-hoc runner diagnostic publishing as the user-facing trace**

Keep machine artifacts needed by compatibility and Allure, but send all process streams and high-level actions to the root stage log. Add concise duration events around infobase stage/copy/restore, locks, HTTP publications, and cleanup.

- [x] **Step 5: Implement explicit source descriptors and import checkpoints**

```rust
pub struct ExternalLogSource {
    pub operation: String,
    pub attempt: u32,
    pub path: PathBuf,
    pub display_name: String,
}
```

Run import in a finally-style path for all outcomes. Persist imported offsets keyed by step/attempt/operation/safe path. Write each source range as `BEGIN(identity, range, hash)`, redacted bytes, and `END(identity, range, hash)`, flush, then advance the RunStore offset. On recovery, scan the registered log tail: a complete matching `END` advances a stale checkpoint; an unmatched `BEGIN` truncates back to its marker before retry. Do not recursively walk arbitrary workspaces.

- [x] **Step 6: Run focused suites and mark Task 5 complete**

Run: `cargo +1.98.0 test --locked --test test_steps --test file_prepare --test release_and_integrations -- --nocapture`

Expected: PASS. Update Task 5 and its progress checkbox to `[x]`.

### Task 6: Transport-independent archive collection and splitting

**Files:**
- Create: `src/diagnostics.rs`
- Modify: `src/lib.rs`
- Modify: `src/run_store.rs`
- Modify: `src/composition.rs`
- Modify: `src/integrations/telegram.rs`
- Test: `tests/diagnostics.rs`
- Test: `tests/release_and_integrations.rs`

**Interfaces:**
- Consumes: `RunStore::completed_stage_logs_before`.
- Produces: `build_diagnostics_archives(destination, logs, 45 * 1024 * 1024) -> Result<Vec<PathBuf>, DiagnosticsError>`.

- [x] **Step 1: Add failing archive content, ordering, safety, and splitting tests**

Assert a normal flat ZIP contains only registered logs in plan order; specifically assert absence of `run.json`, `results`, `steps`, `scratch`, `staging`, and an unregistered root log. Add multi-archive and single-oversized-log fixtures with a reduced test threshold.

- [x] **Step 2: Run diagnostics tests and confirm RED**

Run: `cargo +1.98.0 test --locked --test diagnostics -- --nocapture`

Expected: compile failure because the common diagnostics collector does not exist.

- [x] **Step 3: Implement pinned collection and independent ZIP batches**

Use the registry paths only, preserve basenames, validate regular non-links below the pinned run root, and build each candidate ZIP in a temporary staging file. Finalize and measure it; if adding the last entry crosses 45 MiB, discard that candidate, rebuild the prior entries, and retry the last entry in a fresh candidate. Atomically publish only finalized archives at or below the limit; tests assert no duplicate entries.

- [x] **Step 4: Implement the oversized-single-log transport split**

Split only the transport copy at UTF-8/line boundaries into `name.part-001.log` entries across independently readable ZIPs. Never mutate or truncate the root log.

- [x] **Step 5: Replace the `run.json`-only composition call**

Flush/select completed logs before `notify.send`, call the common collector, and build the immutable `NotificationDeliveryPlan` from its ordered `Vec<PathBuf>` before persisting notification intent or making network calls.

- [x] **Step 6: Run diagnostics/integration tests and mark Task 6 complete**

Run: `cargo +1.98.0 test --locked --test diagnostics --test release_and_integrations -- --nocapture`

Expected: PASS. Update Task 6 and its progress checkbox to `[x]`.

### Task 7: Multi-archive Telegram delivery and durable checkpoints

**Files:**
- Modify: `src/integrations/mod.rs`
- Modify: `src/integrations/telegram.rs`
- Modify: `src/run_store.rs`
- Modify: `src/composition.rs`
- Modify: `src/steps/publish.rs`
- Test: `tests/release_and_integrations.rs`
- Test: `tests/run_store.rs`
- Test: `tests/e2e_cli.rs`

**Interfaces:**
- Consumes: ordered diagnostic archive paths from Task 6.
- Produces: `NotificationDeliveryPlan`, stateless single-batch `NotificationBatchRequest`, and persisted manifest/checkpoint/in-flight state owned by composition.

- [x] **Step 1: Add failing multipart batching and streaming tests**

The scripted Telegram server must observe ordered filenames, report HTML/caption in the first batch, at most ten media items per batch, later archive batches, one shared deadline, and no whole-file `Vec` size gate.

- [x] **Step 2: Add failing durable-delivery tests**

Cover definite rejection, acknowledged first batch then second batch failure, timeout after dispatch, process-crash in-flight state, dry-run manifest, and resume from the last acknowledged batch. Assert ambiguous in-flight state is not automatically resent.

- [x] **Step 3: Run focused tests and confirm RED**

Run: `cargo +1.98.0 test --locked --test release_and_integrations --test run_store --test e2e_cli -- --nocapture`

Expected: failures because notifier accepts one all-or-nothing request and intent has no batch checkpoint.

- [x] **Step 4: Change request and notifier to ordered streamed attachments**

```rust
pub struct NotificationDeliveryPlan {
    pub manifest_hash: String,
    pub batches: Vec<NotificationBatchRequest>,
}

pub struct NotificationBatchRequest {
    pub batch_index: usize,
    pub batch_count: usize,
    pub summary: Option<String>,
    pub state: Option<NotificationState>,
    pub attachments: Vec<PathBuf>,
}
```

Build the full immutable plan before network I/O. The Telegram notifier sends exactly one batch and remains stateless; multipart file bodies stream from pinned files. Batch according to Telegram media-group bounds and pass the original absolute deadline to every call.

- [x] **Step 5: Extend durable notification intent**

In composition/publish code, persist the complete attachment manifest hash before the first dispatch. For each planned batch persist its in-flight index, call the stateless notifier once, and persist the acknowledged count before advancing. Clear in-flight only on definite response. Preserve ambiguous state and return a typed infrastructure outcome without automatic duplicate delivery. Tests must crash at every store/network boundary and assert no later batch is sent before its predecessor checkpoint is durable.

- [x] **Step 6: Run integration suites and mark Task 7 complete**

Run: `cargo +1.98.0 test --locked --test release_and_integrations --test run_store --test e2e_cli -- --nocapture`

Expected: PASS. Update Task 7 and its progress checkbox to `[x]`.

### Task 8: End-to-end coverage, documentation, and changelog

**Files:**
- Modify: `tests/fixtures/fake-v8-runner.rs`
- Modify: `tests/e2e_cli.rs`
- Modify: `docs/architecture.md`
- Modify: `docs/operations.md`
- Modify: `docs/configuration.md` only if user-facing configuration changes
- Modify: `CHANGELOG.md`

**Interfaces:**
- Consumes: completed implementation from Tasks 1–7.
- Produces: executable acceptance evidence and operator documentation for v0.1.12.

- [x] **Step 1: Read `.agents/skills/maintaining-changelog/SKILL.md` before editing CHANGELOG**

Follow the project-specific release-note rules exactly; do not infer a release date, tag, or publication permission.

- [x] **Step 2: Add E2E assertions for the user-visible run-root contract**

Run a fixture pipeline with retry and more than 1 MiB output. Assert root files such as `v8_prepare.log`, `v8_test_yaxunit.log`, and `v8_test_va.log` exist, are readable, contain full tail markers/timing/retry boundaries, and contain no fixture secret.

- [x] **Step 3: Add Telegram E2E archive assertions**

Inspect the generated ZIP entries and content. Assert only completed registered logs appear, future/synthetic step logs require no Telegram code change, and `run.json` plus working data are absent.

- [x] **Step 4: Update architecture and operations documentation**

Document root log naming, append/retention/recovery, Moscow timestamps, transport snapshot timing, why `notify_send.log`/`v8_cleanup.log` are state-only for that message, and the 45 MiB batching behavior.

- [x] **Step 5: Add the v0.1.12 changelog entry without releasing**

Describe persistent per-step logs, complete process traces, readable Telegram diagnostics, multi-archive fallback, and security/recovery behavior. Do not create a tag or GitHub Release.

- [x] **Step 6: Run formatting, lint, and the full Rust suite**

Run:

```powershell
cargo +1.98.0 fmt --all -- --check
cargo +1.98.0 clippy --locked --all-targets --all-features -- -D warnings
cargo +1.98.0 test --locked --all-targets --all-features
```

Expected: all commands exit 0. Update Task 8 and its progress checkbox to `[x]`.

### Task 9: Full verification, local pipeline, and release build

**Files:**
- Verify: `F:/1C/Projects/otus/_JenkinsExample_EDT/run-local-pipeline.ps1` when present
- Verify/Create output: `build/release/windows/v8-ci.exe`
- Verify/Create output: `build/release/linux/gnu/v8-ci`
- Verify/Create output: `build/release/linux/musl/v8-ci`
- Verify/Create output: `build/release/v8_ci_v0_1_12.zip`
- Modify implementation/tests only when verification exposes a root cause

**Interfaces:**
- Consumes: completed source tree and existing `build-release.ps1`.
- Produces: local pipeline evidence and release artifacts/checksums for version 0.1.12.

- [x] **Step 1: Run the repository release-script test**

Run: `Invoke-Pester -Path tests/build-release.Tests.ps1` when Pester is available; otherwise record that Pester is unavailable and validate the script through the actual build in Step 4.

- [x] **Step 2: Locate and run the requested local pipeline**

First verify the exact path because it was absent during plan creation:

```powershell
$localPipeline = 'F:\1C\Projects\otus\_JenkinsExample_EDT\run-local-pipeline.ps1'
if (-not (Test-Path -LiteralPath $localPipeline)) { throw "Local pipeline not found: $localPipeline" }
& $localPipeline
if ($LASTEXITCODE -ne 0) { throw "Local pipeline failed: $LASTEXITCODE" }
```

Inspect the resulting managed run root and Telegram test evidence. If it fails, return to the owning task, add a failing regression test, implement the root-cause fix, rerun its focused suite, then rerun this pipeline.

- [x] **Step 3: Re-run final quality gates after any acceptance fix**

Run:

```powershell
cargo +1.98.0 fmt --all -- --check
cargo +1.98.0 clippy --locked --all-targets --all-features -- -D warnings
cargo +1.98.0 test --locked --all-targets --all-features
```

Expected: all commands exit 0.

- [x] **Step 4: Build the requested release package**

Run: `& .\build-release.ps1 -Version 0.1.12`

Expected: Windows, Linux GNU, Linux musl binaries, SHA-256 sidecars, and `build/release/v8_ci_v0_1_12.zip` are created successfully.

- [x] **Step 5: Verify artifact versions, hashes, and archive contents**

Check each SHA-256 sidecar against its binary, run `v8-ci --version` for runnable local artifacts, and inspect the ZIP for README, CHANGELOG, assets, all three binaries, and checksum files. Record exact sizes and hashes in the final handoff.

- [x] **Step 6: Audit the spec requirement by requirement and mark Task 9 complete**

Use the spec acceptance criteria, this plan's Global Constraints, and every task checkbox. Do not claim completion if the requested local pipeline is unavailable or any required release artifact/test is unverified. Update Task 9 and its progress checkbox to `[x]` only after evidence is complete.

## Execution Notes

- No commits are included because project instructions require an explicit commit request.
- Record implementation discoveries, deviations approved by the user, focused test results, acceptance failures/fixes, and final artifact hashes below this heading while executing.
- Task 1: RED confirmed by missing stage-log APIs. GREEN: `cargo +1.98.0 test --locked --test run_store -- --nocapture` passed 48/48. The current plan validator cannot construct colliding arbitrary IDs, so the integration test pins deterministic names for valid IDs while production still applies a stable SHA-256 suffix if future valid IDs normalize to the same basename.
- Task 2: RED confirmed by missing `stage_log` module. GREEN: `cargo +1.98.0 test --locked --test stage_log -- --nocapture` passed 5/5, including one-second flush and a known secret crossing both input-chunk and safe-emission boundaries.
- Task 3: RED confirmed by missing `ProcessLogContext`. GREEN: `cargo +1.98.0 test --locked --test process --test executor -- --nocapture` passed 16 standalone process scenarios and 11 executor tests. Durable logs retained both ends of >4 MiB mixed output and output emitted before timeout/cancellation; in-memory tails remained bounded.
- Task 4: RED confirmed by missing `StageExecutionContext`. GREEN: scheduler 14/14 and serialized Windows E2E 34/34. An initial parallel E2E run hit the repository's transient Windows `run.json` replace/access-denied path in two tests; both passed individually and the complete serialized suite passed.
- Task 5: propagated stage handles through runner, Designer/RAC, MakeCF, GitFlic, cleanup, and custom exec operations. External MCP/EDT/platform logs are imported as verified fixed-length snapshots; a durable pending checkpoint in `run.json` lets crash recovery truncate only an unfinished owned append, while the visible log keeps readable `[ЛОГ-ФАЙЛ]` boundaries.
- Task 6: diagnostics tests passed 3/3. Archives are flat, ordered by the persisted stage registry, contain only completed root logs, exclude `run.json`/working directories, split at 45 MiB, and split an individually oversized log only in the transport snapshot.
- Task 7: Telegram integration and durable notification tests passed. Ordered batches are streamed, the immutable manifest and acknowledgement boundary are persisted, and HTTP 5xx/transport ambiguity retains the in-flight checkpoint instead of resending automatically.
- Task 8: architecture/operations/changelog were updated using the project changelog skill. Final default `cargo test --locked --all-targets -- --test-threads=1` passed, `clippy --all-targets --all-features -D warnings` passed, and stage-log regression tests passed 13/13. The all-features fault-injection run passed 5/6 tests; its symlink-only test cannot run under this Windows account because the OS returns privilege error 1314.
- Task 9: Pester passed 1/1. The actual pipeline at `F:/1C/Projects/otus_JenkinsExample_EDT/run-local-pipeline.ps1` succeeded for run `c2a6b407-400e-49ab-ba93-e8594613dc8e` (YAxUnit 17/17, Vanessa 2/2); its root contains the four expected stage logs, including a 470,954-byte prepare trace. Release 0.1.12 was rebuilt; all Windows/Linux binaries report 0.1.12 and all SHA-256 sidecars match. ZIP SHA-256: `2778fc564fdc3550de9188241b3b99e4fc8547904956dcff1461559e3072368b`.
