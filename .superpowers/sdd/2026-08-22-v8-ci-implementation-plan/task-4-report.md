# Task 4 implementation report

## TDD evidence

- RED: `cargo test --test run_store`
  - Failed with unresolved `domain::{StepState, aggregate_exit}` and missing
    `run_store` module, exactly because Task 4 production APIs did not exist.
- GREEN attempt: `cargo test --test run_store`
  - 8 passed; lease reconciliation failed because Windows reports live lock contention
    as `ERROR_LOCK_VIOLATION` (33), not `WouldBlock`.
- GREEN: focused lease test followed by `cargo test --test run_store`
  - Passed 9/9 after classifying Windows sharing/lock violations as expected contention.
- GREEN: expanded `cargo test --test run_store`
  - Passed 11/11 including real Windows junction escape, secret-bearing exec plan,
    read-only lease exposure, atomic version rewrites, cleanup safety/failure, and
    abandoned-run reconciliation.
- Quality RED: `cargo clippy --all-targets -- -D warnings`
  - Flagged unspecified truncate semantics on the persistent lease file.
  - Fixed with explicit `.truncate(false)`; lease contents are never rewritten.

## Final gates

- `cargo test --test run_store`: PASS (11 passed)
- `cargo fmt --check`: PASS
- `cargo clippy --all-targets -- -D warnings`: PASS
- `cargo test --all-targets`: PASS (50 passed total)
- `git diff --check`: PASS

## Self-review

- Runtime production paths contain no `unwrap`, `expect`, or `panic`.
- Existing JSON/artifact targets are never deleted before replacement; Windows uses
  `ReplaceFileW`, and temporary files are flushed and synced before replacement.
- Cleanup can only act on registered canonical paths matching the five allowed database
  shapes; inaccessible, changed, or escaping payloads remain recorded and force Infra.
- The OS lease remains owned by `RunStore` through cleanup and terminal persistence;
  reconciliation uses nonblocking exclusive acquisition and ignores nonterminal runs.
- `run.json` is versioned and contains only stable state/artifact/cleanup/exit views, never
  Plan or raw exec payload data.

## Review fix RED evidence

- `cargo test --test run_store cancellation_wins_then_infra_then_tests`: RED — Running
  aggregated to Success.
- `cargo test --test run_store active_lease_blocks_reconciliation_and_retention_survives_abandonment`:
  RED — reconciliation deleted intentionally retained diagnostics.
- `cargo test --test run_store create_rejects_managed_root_junction`: RED — a Windows
  junction at `<build>/v8-ci` was followed and populated outside the build root.
- `cargo test --test run_store publication_rejects_source_and_target_escape`: RED — an
  artifact replaced `.lease`, invalidating the lock identity.

## Review fix GREEN evidence

- Replaced ambient cleanup and POSIX publication with `cap-std` capability-relative
  operations, pinned `v8-ci`, `.leases`, and run directories with no-follow handles, and
  rejected Windows junctions at every managed boundary. Windows atomic replacement holds
  pinned no-follow source/target parent handles for the complete `ReplaceFileW` call.
- Moved leases to protected `<build>/v8-ci/.leases/<run-id>.lock`, opened no-follow, and
  replaced `fs2` with Rust 1.94 `File::try_lock` / typed `TryLockError`.
- Added typed `ArtifactDestination`, typed `StepId` transitions, a legal transition table,
  structured `StateReason` redacted by the store, and Infra aggregation for nonterminal states.
- Persisted `terminalizing` before cleanup, made retained intent crash-durable, acquired the
  lease before reading state, and taught reconciliation to resume cleanup/publication intent
  without touching active or intentionally retained runs.
- Added cleanup entries with payload kind, exact confined path, recursively released bytes,
  duration, and structured operation/error evidence; I/O errors now retain operation/path.
- Added adversarial tests for managed/lease/run/destination junctions, target escape,
  child-process lease exclusion, active malformed state, tampered cleanup targets,
  terminalizing crash recovery and retention, successful existing-target replacement, and
  durable publication recovery. A precise post-replacement failure injection proves the
  distinct `ArtifactPublishedStatePending` result and durable recovery intent.

## Review fix final gates

- `cargo test --test run_store`: PASS (24 passed, 0 failed).
- `cargo fmt -- --check`: PASS.
- `cargo clippy --all-targets --all-features -- -D warnings`: PASS.
- `cargo test --all-targets --all-features`: PASS (64 tests across all targets; 0 failed).
- `git diff --check`: PASS.
- Production panic scan: no `unwrap`, `expect`, `panic!`, or `unreachable!` outside the
  private unit-test module in `src/run_store.rs`.

## Fix round 2 TDD evidence

- RED: the transition test failed to compile when calling `RunStore::create` with a
  `RedactionSet`; the old one-argument constructor silently installed an empty set.
- GREEN: `RunStore::create` now requires explicit redactions and all callers compile and pass.
- RED: lifecycle regressions failed to compile because `PlanAlreadyWritten` and `NotRunning`
  did not exist; terminalizing-with-empty-payload reconciliation also reported no cleanup.
- GREEN: plan initialization is one-shot, every public mutation is lifecycle-gated with typed
  errors, and every abandoned `Terminalizing` record is finalized.
- RED: cleanup diagnostics failed to compile without structured size errors, while a failed
  removal incorrectly reported its inspected eight bytes as released.
- GREEN: size inspection has separate structured evidence and released bytes include only
  successful removals.
- RED: pre-replacement recovery left the old equal-size artifact in place, and missing-stage
  recovery falsely confirmed that old artifact instead of reporting failure.
- GREEN: artifact metadata and durable intent carry SHA-256; recovery retries a present stage,
  confirms a consumed stage by hash, and persists explicit Infra ambiguity without clearing the
  intent when content does not match.
- RED: the valid-source injected replacement test published over the existing artifact because
  no pre-replacement failure seam existed.
- GREEN: the unit seam now proves a real staged source plus injected replacement failure leaves
  both the prior target and durable retry intent intact.
- RED: replacing `.leases/<run>.lock` let a child process acquire a second file lock and treat the
  active run as abandoned.
- GREEN: Windows uses a named kernel mutex scoped by canonical managed-root path and run id, plus
  an in-process ownership registry for recursive mutex semantics; lease-path replacement remains
  excluded cross-process.
- RED: the Windows ancestor-stabilization test initially had no guard implementation; the first
  root-relative rename attempt also exposed `ERROR_INVALID_PARAMETER` before the supported
  handle-source/guarded-absolute-target form was used.
- GREEN: Windows JSON/artifact replacement renames an opened source handle while non-delete-sharing
  handles pin every ancestor; recursive cleanup deletes opened no-follow handles. POSIX JSON and
  artifact replacement use `Dir::rename`. Publication syncs the staged file and both parent
  directories before clearing intent.

## Fix round 2 trust boundary

- Windows lease identity is a non-unlinkable named kernel object; filesystem lease markers are not
  security identities.
- Unix retains advisory file locking. The managed root must be writable only by cooperating
  v8-ci processes: a same-user malicious writer can replace advisory-lock paths. This limitation
  is documented on `RunLease` rather than claimed away.
- POSIX capability-relative mutation and Windows no-follow handles defend against synchronized
  pathname substitution within that supported boundary.

## Fix round 2 final gates

- `cargo test --test run_store`: PASS (31 passed).
- Task 4 unit failure seam: PASS (3 passed).
- `cargo fmt -- --check`: PASS.
- `cargo clippy --all-targets --all-features -- -D warnings`: PASS.
- `cargo test --all-targets --all-features`: PASS (73 tests, 0 failed).
- `git diff --check`: PASS.
- Production panic scan: no `unwrap`, `expect`, `panic!`, or `unreachable!` before the private
  `#[cfg(test)]` module.
- Runtime platform: Windows. POSIX symlink and pinned-directory swap regressions were added behind
  `cfg(unix)`, but no Unix Rust target is installed on this host, so they were not executed here.
