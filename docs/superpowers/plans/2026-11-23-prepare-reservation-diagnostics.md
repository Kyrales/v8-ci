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
- A prepare-only CI segment states that dependent tests did not start.
- Conflicting metadata for the same run ID yields an identity error with no advice to remove the reservation.

## Task 1. Preserve the reservation refusal

**Files:** `src/continuation/reservation.rs`, `src/run_store.rs`, `src/run_store/ownership.rs`, `tests/reservation.rs`.

**Interface:** Add `ReservationError::AmbiguousOwners` and attach the observed path and owner to `ReservationError::ForeignOwner`. Carry the checked database reference with the typed cause in `RunStoreError::Reservation`, since a legacy run can verify several databases.

- [x] Extend `legacy_uppercase_record_remains_addressable_after_partial_release` to assert the foreign owner and exact canonical path, then assert `AmbiguousOwners` with two matching active files. Extend the mutation test to check missing records, successful reacquisition by the owning run and mismatched metadata under the same run ID.
- [x] Run `cargo test --locked --test reservation` and verify the new assertions fail against the old error variants. Check that a mismatched identity with the same run ID fails the targeted test before tightening the foreign-owner classification.
- [x] Pass `&Path` into the `ReservationStore::with_record` transition alongside `Option<&DurableReservation>`. Use that path and the observed identity for the foreign-owner error on claim, continue and begin-mutation checks. Return ambiguity at the multiple-match check. Preserve all acceptance conditions and only classify unreleased matching records with a different run ID as foreign reservations.
- [x] Carry the error through `RunStore::claim_reservation`, `RunStore::begin_reservation_mutation`, and the legacy `verify_server_resources` / `begin_server_resources_mutation` checks when called before prepare. Keep missing-record evidence distinct from identity, lifecycle and I/O errors. Preserve the generic error for file reservations so an error after file preparation cannot publish parser diagnostics from a reservation record.
- [x] Run `cargo test --locked --test reservation --test continuation --test run_store`. Repeat the suites as part of the final `cargo test --locked`.

## Task 2. Publish the refusal and verify step behavior

**Files:** `src/composition.rs`, `src/scheduler.rs`, `src/scheduler/graph.rs`, `tests/e2e_cli.rs`.

**Interface:** Add `prepare_reservation_failure(reference: &str, error: &RunStoreError, ci: Option<&CiContext>, redactions: &RedactionSet) -> StepExecutionOutcome` for the reservation claim and mutation checks before execution in `PipelineStepExecutor::prepare_access`. Publish the prepared message from the scheduler's progress reporter.

- [x] Add a managed CLI regression using the fake runner and server tool. Seed the durable directory and assert stderr contains the owner line, trusted owner URL, exact JSON path, conditional removal instruction, completion code and dependency reason. Assert `run.json` records `prepare.reservation` and the trace has zero `/RestoreIB` calls. Cover an ambiguous match, another project, a nonnumeric owner pipeline ID and a segment ending at `v8.prepare`.
- [x] Add targeted formatter cases for `Missing`, invalid reservation, a local owner, control characters, redaction of a multiline secret and extraction of the database name from a full connection reference.
- [x] Run `cargo test --locked --test e2e_cli prepare_reservation_conflict_is_visible_in_managed_ci` and confirm the regression fails on the original completion line.
- [x] Build and redact the English diagnostic from the typed error and the selected database reference. Get CI context from `RunStore::ci_context`, validate it and require a matching project before constructing `/-/pipelines/<owner-id>` from the trusted project URL. Add the DT and dependent-test consequences at the pre-prepare call site. Use the normal failure outcome for persistence.
- [x] In `finish_stage`, publish `prepare.reservation` diagnostics for `v8.prepare`, independently of `is_non_retryable`. Use a common dependency reason in `update_readiness` and the graph scheduler loop so both publish `reason=v8.prepare failed [prepare.reservation]`, including downstream dependency skips. Preserve other completion, skip and retry behavior. Keep pre-scheduler validation and its error classification intact.
- [x] Run `cargo fmt --all -- --check`, `cargo test --locked`, and `git diff --check`. Run `./build-release.ps1` and verify two Windows executables, GNU and musl Linux binaries, matching SHA-256 files and the versioned archive (`v8_ci_v0_1_22.zip`) in `build/release`.
