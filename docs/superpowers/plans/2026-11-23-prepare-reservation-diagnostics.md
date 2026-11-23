# Prepare Reservation Diagnostics Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make a server infobase reservation refusal actionable from the normal CI log.

**Architecture:** Keep the reservation owner and selected file from the locked lookup. Carry the typed cause to `v8.prepare` and use its existing failure outcome to persist and publish the diagnostic.

**Tech Stack:** Rust, existing reservation store and scheduler, PowerShell release script.

**Spec:** `docs/superpowers/specs/2026-11-23-prepare-reservation-diagnostics-design.md`

## Global Constraints

- Preserve `infra-failed`, `prepare.reservation`, retry and dependency semantics, and the existing reservation schema and decisions.
- Use English for the console diagnostic. Pass the output through existing redaction and escape control characters in data taken from reservation files and paths.
- Use the observed absolute JSON path. Require a verified matching GitLab project and a numeric owner pipeline ID for the link.
- Run `./build-release.ps1` from the root and verify standard `build/release` outputs. Leave running applications alone if they lock a release file.

## Review Focus

- A legacy case-sensitive filename is the exact path displayed even when the requested reference has another case.
- A local owner, a different GitLab project and an invalid pipeline ID yield no pipeline URL.
- Missing, multiple and unreadable candidates yield distinct accurate messages, with no removal instruction.
- An error after preparation starts yields no claim that DT restore never started.
- A valid own reservation preserves preparation and its existing runner invocation.

## Task 1. Preserve the reservation refusal

**Files:** `src/continuation/reservation.rs`, `src/run_store.rs`, `src/run_store/ownership.rs`, `tests/reservation.rs`.

**Interface:** Add `ReservationError::AmbiguousOwners` and `ReservationError::OwnedByAnotherRun { path: PathBuf, owner: Box<ReservationIdentity> }`. Add `RunStoreError::Reservation(ReservationError)` for source propagation at the reservation claim and prepare mutation entry points.

- [ ] Extend `legacy_uppercase_record_remains_addressable_after_partial_release` to claim with another owner before release and assert the foreign owner and exact canonical path. Add a test with two matching active files asserting `AmbiguousOwners`. Assert `Missing` when mutating a missing reservation and keep the malformed-record and successful-owner tests.
- [ ] Run `cargo test --locked --test reservation` and verify the new assertions fail against the old error variants.
- [ ] Pass `&Path` into the `ReservationStore::with_record` transition alongside `Option<&DurableReservation>`. Use that path and the observed identity for the foreign-owner error on claim, continue and begin-mutation checks. Return ambiguity at the multiple-match check. Preserve all current acceptance conditions, including the `Released` handling of each operation. Keep registration, release, and cleanup decisions intact.
- [ ] Carry the error through `RunStore::claim_reservation`, `RunStore::begin_reservation_mutation`, and the legacy `verify_server_resources` / `begin_server_resources_mutation` checks when called before prepare. Keep missing-record evidence distinct from identity, lifecycle and I/O errors.
- [ ] Run `cargo test --locked --test reservation --test continuation --test run_store`.

## Task 2. Publish the refusal and verify step behavior

**Files:** `src/composition.rs`, `src/scheduler.rs`, `tests/e2e_cli.rs`.

**Interface:** Add `prepare_reservation_failure(reference: &str, error: RunStoreError, ci: Option<&CiContext>, redactions: &RedactionSet) -> StepExecutionOutcome` for the two pre-prepare failure returns in `PipelineStepExecutor::prepare_access`. Publish the prepared message from the scheduler's progress reporter.

- [ ] Add a managed CLI regression based on the `graph_segment_then_report` setup in `tests/e2e_cli.rs` and its fake runner. Seed the durable directory using `ReservationStore`. Assert stderr contains the approved owner line, trusted owner URL, exact JSON path, conditional removal instruction, completion code and dependency reason. Assert `run.json` records `prepare.reservation` and the trace has zero `/RestoreIB` calls for the blocked base. Add cases proving a valid own reservation reaches preparation and multiple matching records mention ambiguity without a file or removal hint.
- [ ] Add targeted formatter cases for `Missing`, unreadable or invalid reservation, local owner, mismatched project, invalid pipeline ID and control characters. Add scheduler coverage proving a post-prepare reservation failure does not claim that restore never started.
- [ ] Run `cargo test --locked prepare_reservation` and confirm the new checks fail against current output.
- [ ] Build and redact the English diagnostic from the typed error and the selected database reference. Get CI context from `RunStore::ci_context`, validate it and require a matching project before constructing `/-/pipelines/<owner-id>` from the trusted project URL. Use the example in the spec for output order, severity and content. Use the normal failure outcome for persistence.
- [ ] In `finish_stage`, publish `prepare.reservation` diagnostics for `v8.prepare`, independently of `is_non_retryable`. In `update_readiness`, read the blocked producer's outcome before reporting the skip and show `reason=v8.prepare failed [prepare.reservation]` for that cause. Preserve other completion, skip and retry behavior.
- [ ] Run `cargo fmt --all -- --check`, `cargo test --locked`, and `git diff --check`. Run `./build-release.ps1` and verify two Windows executables, GNU and musl Linux binaries, matching SHA-256 files and `v8_ci_v<version>.zip` in `build/release`.
