# Parallel VA Tag Groups Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Run one contiguous block of Vanessa Automation steps concurrently with isolated Docker containers or server databases, per-step tag filters, retries, and complete result publication.

**Architecture:** Extend the pipeline model so repeated VA instances have stable IDs and carry `tag`/`untag` filters. The planner emits a VA barrier and per-group dependencies; a dedicated block executor owns concurrent workers while serializing `RunStore` mutations. Result paths, server assignments, snapshots, GUI editing, and staged execution use the same group identity.

**Tech Stack:** Rust, Tokio, serde/YAML, existing v8-runner effective configuration, Docker executor, server infobase leases, WPF/.NET GUI, existing Allure and run-store artifacts.

**Spec:** `docs/superpowers/specs/2026-10-13-va-parallel-tag-groups-design.md`

## Global Constraints

- All `v8.test.va` steps in a pipeline form one contiguous block; other steps may appear only before or after it.
- Docker and server executors support the new block; local executor accepts the same
  repeated VA configuration but executes its groups sequentially.
- A server `databases.va` list maps by VA-group order and must be unique against prepare, YAxUnit, and other VA databases.
- `tag`/`untag` override profile tag filters only when supplied; `tag` wins on overlap.
- A group failure does not cancel sibling groups; `report.publish` may publish collected results after group failure or timeout.
- Legacy single VA without filters retains ID `v8.test.va`, old artifact paths, and retry-on-`TestFailed` behavior.
- No implementation may claim successful empty selection from missing Allure files; v8-runner must provide an explicit zero-selection signal.

## Review Focus

- Repeated built-in IDs and stable snapshot/continuation identity: planner and plan tests must assert deterministic IDs and legacy compatibility.
- Barrier readiness and failure publication: scheduler tests must prove every sibling completes before the next step and report publication is allowed after a group timeout.
- Server list cardinality and lease isolation: configuration and server-provider tests must map each group to a distinct Ref and reject collisions.
- Allure namespace collisions: artifact tests must cover identical basenames across groups and attempts, including attachment references.
- Retry quiescence and empty selection: tests must distinguish confirmed zero selection from missing output and must block retry when resources remain.

---

### Task 1: Model repeated VA steps and YAML validation

**Files:**
- Modify: `src/config/model.rs` (`RawExtendedStep`, `StepSpec`, `DatabaseAssignments`)
- Modify: `src/config/validate.rs`
- Modify: `src/domain/step.rs`
- Test: `tests/config.rs`, `tests/planner.rs`

**Interfaces:**
- `StepSpec::BuiltIn` carries optional `VaStepSelection { tag: Vec<String>, untag: Vec<String> }` for VA only.
- `DatabaseAssignments.va` preserves the legacy single-name representation while exposing a normalized ordered list to server validation.
- Validation returns a specific error for non-contiguous VA steps, malformed tag entries, duplicate/short/long server lists. Local repeated VA remains valid and runs sequentially.

- [x] Add failing tests for three repeated VA steps, legacy single VA, tag normalization,
  and a non-VA step splitting the block. Stable planner IDs are tested in Task 2.
- [x] Add failing tests for server list cardinality and conflicts with `prepare`/`yaxunit`.
- [x] Implement serde fields `tag` and `untag` with comma splitting, trimming, duplicate removal, and empty-value handling.
- [x] Implement pipeline-level validation and normalized server assignment resolution
  without changing legacy one-name configs; do not reject local repeated VA, only keep
  its execution sequential.
- [x] Run `cargo test --test config --test planner` and verify the new cases pass.
- [x] Commit the model and validation changes.

### Task 2: Stable plan IDs, barrier, and staged frontier

**Files:**
- Modify: `src/planner.rs`
- Modify: `src/domain/plan.rs`, `src/domain/step.rs`
- Modify: `src/lib.rs`, `src/gui_preflight.rs`
- Test: `tests/planner.rs`, `tests/continuation.rs`, `tests/cli.rs`

**Interfaces:**
- `PlanNode` exposes the stable group `StepId` and optional VA selection payload.
- The planner emits one barrier node for the VA block; all group nodes depend on prepare and all following nodes depend on the barrier.
- `prefix_through(v8.test.va)` resolves the whole VA block in staged mode; executable snapshots retain group ID, filters, and server assignment.

- [x] Add failing planner tests for repeated IDs, one contiguous block, barrier dependencies, and rejected split blocks.
- [x] Add failing staged/continue tests proving the whole block is the frontier and legacy single-VA behavior is unchanged.
- [x] Replace duplicate built-in rejection with per-instance IDs while preserving uniqueness for other built-ins.
- [x] Add barrier dependency construction and snapshot serialization/restoration for selection and assignment metadata.
- [x] Update GUI preflight frontier resolution to understand the block atomically.
- [x] Run `cargo test --test planner --test continuation --test cli`.
- [x] Commit the plan and staged-execution changes.

### Task 3: Concurrent VA block execution

**Files:**
- Modify: `src/scheduler.rs`
- Modify: `src/composition.rs`, `src/lib.rs`
- Modify: `src/runner/mod.rs`, `src/steps/test.rs`
- Modify: `src/infobase/mod.rs`, `src/infobase/file.rs`, `src/infobase/server.rs`
- Test: `tests/e2e_cli.rs`, new focused scheduler tests near existing scheduler tests

**Interfaces:**
- Add a block execution entry point that accepts the ordered VA nodes and returns one outcome per group plus a barrier outcome.
- Before production wiring, introduce a worker request/result interface that does not
  hold `&mut RunStore` during runner execution or database materialization. Workers use
  independent executor/provider contexts and group-scoped logs. A `RunStoreAccess` view
  serializes short synchronous registration and artifact transactions on one owned
  store; no shared transaction may retain its guard during an async operation.
- The ordinary and staged production paths dispatch the block executor for grouped VA nodes; the local executor drives these workers sequentially. Legacy single VA retains the existing serial path.

- [x] Add a failing scheduler test with two delayed workers and a following step; assert both workers overlap and the following step waits for both terminal outcomes.
- [x] Add a failing test where one worker fails or times out and the sibling completes; assert the block aggregates failure without cancellation.
- [x] Refactor `TestStepExecutor`, `RunnerClient`, and `InfobaseProvider` calls so the
  long-running portion uses the worker interface and short registration events own the
  mutable store.
- [x] Add a production-composition test with a fake runner/provider proving two groups
  overlap while store updates remain serialized.
- [x] Implement worker lifecycle, barrier completion, cancellation handling, and serialized store mutations.
- [x] Wire ordinary and staged production paths and preserve single-step and local sequential execution.
- [x] Run focused scheduler/e2e tests and verify no resource remains after cancellation.
- [x] Commit the execution changes.

### Task 4: Per-group VA configuration and server isolation

**Files:**
- Modify: `src/composition.rs`, `src/steps/test.rs`
- Modify: `src/runner/effective.rs`, `src/runner/mod.rs`
- Modify: `src/infobase/server.rs`
- Test: `tests/file_prepare.rs`, `tests/gui_server_cleanup.rs`, runner/effective-config tests

**Interfaces:**
- `TestRequest` carries the group ID and normalized tag selection.
- Effective VAParams apply step filters over profile tag filters, preserve feature/export paths, and emit explicit zero-selection metadata.
- Server consumer materialization resolves the indexed VA assignment, acquires an independent lease, and records it under the group ID.

- [ ] Add failing tests for tag precedence, profile-filter override, export-scenario availability, indexed server bases, and lease collision rejection.
- [x] Implement per-group effective config and runner argument/parameter propagation.
- [x] Implement indexed server assignment, independent leases, and cleanup on failure/cancellation.
- [ ] Define the exact v8-runner response field and version/capability requirement for
  explicit zero selection before coding the parser. Add contract fixtures in
  `src/runner/compat.rs` and `tests/runner_contract.rs` for confirmed zero,
  missing signal, contradictory signal, and missing Allure output; old runners must
  fail validation or retain the existing infrastructure-error behavior.
- [ ] Run the focused runner, server, and materialization tests.
- [ ] Commit configuration and isolation changes.

### Task 5: Retry, timeout, and publication policy

**Files:**
- Modify: `src/scheduler.rs`, `src/composition.rs`
- Modify: `src/domain/state.rs`, `src/run_store.rs`
- Test: scheduler and e2e tests

**Interfaces:**
- Legacy single VA retries only `TestFailed`; tagged/multi-group VA retries `TestFailed`, timeout, and confirmed `InfraFailed` after quiescence.
- `quiesce_before_retry` confirms process termination, materialized cleanup, and server lease release; failure produces `retry.quiescence` for that group only.
- Report publication is allowed after group-level failure/timeout but remains blocked after global cancellation or unsafe resource state.

- [x] Add failing tests for legacy retry compatibility, tagged timeout retry, infra retry, quiescence failure, and sibling continuation.
- [x] Implement outcome classification and group-specific retry policy.
- [x] Implement publication continuation exception and preserve global cancellation safeguards.
- [x] Run scheduler, continuation, and report publication tests.
- [x] Commit retry and publication changes.

### Task 6: Artifact namespace and Allure merge

**Files:**
- Modify: `src/steps/test.rs`, `src/run_store.rs`
- Modify: `src/integrations/allure.rs`, `src/composition.rs`
- Test: `tests/release_and_integrations.rs`, new VA artifact tests

**Interfaces:**
- Group results use `results/tests/va/<group_id>/attempt-N`; diagnostics use the matching group namespace.
- Legacy single VA retains old destinations.
- Allure merge rewrites basenames with deterministic full-namespace prefixes
  including group ID and attempt, and updates JSON attachment references separately for
  every namespace before upload.

- [x] Add failing tests for two groups with identical result and attachment basenames,
  identical basenames across repeated attempts of one group, and legacy path compatibility.
- [x] Implement group-scoped destinations and metadata registration.
- [x] Implement deterministic Allure collision renaming with attachment-reference updates.
- [x] Verify cleanup and continuation can recover all group artifacts.
- [x] Run focused artifact and integration tests.
- [x] Commit artifact changes.

### Task 7: GUI configuration and run history

**Files:**
- Modify: `gui/V8Ci.Gui/Configuration/OrchestratorFields.cs`
- Modify: `gui/V8Ci.Gui/Configuration/FieldValidation.cs`
- Modify: `gui/V8Ci.Gui/Configuration/PipelineEditor.cs` and the owning pipeline views/view models
- Modify: `gui/V8Ci.Gui/Views/RunViewModel*.cs` and run summary/history models
- Test: `gui/V8Ci.Gui.Tests/ConfigurationFormTests.cs`, `PipelineEditorTests.cs`, `FieldValidationTests.cs`, and pipeline/run view tests

**Interfaces:**
- The editor reads/writes `tag` and `untag` on each VA step and displays the contiguous-block validation error.
- Run history displays group ID, tags, assigned database/container, outcome, retry attempts, and zero-selection status.

- [ ] Add failing GUI tests for editing fields, validation of split blocks, removal of
  `tag`/`untag` when changing a step away from VA, unknown-field rejection, and rendering
  multiple group outcomes.
- [ ] Implement orchestrator field metadata, editor bindings, shared validation messages,
  and roundtrip behavior; runner's `v8project.schema.json` is changed only if it owns
  the relevant document, not by assumption.
- [ ] Implement run-summary/history group projection while preserving legacy single-VA display.
- [ ] Run the focused GUI test suite.
- [ ] Commit GUI changes.

### Task 8: End-to-end verification and documentation

**Files:**
- Modify: `docs/configuration.md`, `v8ci.example.yaml`, relevant GUI schema/docs
- Test: targeted Rust/GUI suites plus Docker/server acceptance fixtures

- [x] Add configuration examples for Docker and server multi-group VA, including retry and report publication.
- [ ] Run all targeted Rust tests, GUI tests, schema validation, and available Docker/server acceptance tests.
- [ ] Verify mixed success/timeout, export scenarios, overlapping tags, empty selection, cleanup, staged frontier, and continuation evidence.
- [x] Review `git diff` and `git status`, then commit the implemented feature; live 1C acceptance remains environment-dependent.
