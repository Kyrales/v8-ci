# SDD ledger — plan: docs/specs/2026-08-22-v8-ci-implementation-plan.md

## Baseline

- Branch: `feat_main_v1`
- Start commit: `d239b4e`
- Initial tree: clean; specifications only, no Rust crate or baseline test suite.
- Preflight review: `/root/preflight_plan_review`, `gpt-5.6-sol`, high.

## Preflight consistency scan

| Tasks / interface | Producer → consumer | Finding / ruling |
|---|---|---|
| T1 | CLI → later runtime | Conflict: `HostPolicy` and exit type were forward references. Ruling: T1 defines domain `AppExitCode`; `main` alone maps it to `std::process::ExitCode`; policy resolution starts in T2. Cost if wrong: small API rename/refactor. |
| T2 | config → T6/T7/T12 | Conflict: runtime validation depended on future `ExecutorContext`, and integration security/dry-run were absent. Ruling: T2 owns static validation plus an executor-independent runtime-probe port; add allowlisted config env, trusted endpoints, and `PublishMode`. Cost if wrong: config schema compatibility change. |
| T3 | plan → T8 | `exec` semantics were missing. Ruling: registry includes `exec` as an explicit ordinal node; dependencies remain typed, ordinal never implies dependency. Cost if wrong: planner contract adjustment. |
| T4 | run store → T8/T9/T11 | Active-run reconciliation lacked a lease. Ruling: `RunStore` holds a run lease through terminal write and cleanup; reconciliation requires a nonblocking exclusive lease. Cost if wrong: crash-recovery redesign. |
| T5 | process port → T6/T7/T11/T12 | Self-consistent; all external processes, including Docker/RAC/Designer/ibcmd, must use this boundary. |
| T6 | executor → T7 | Conflict: runner version parsing was ordered after executor probing. Ruling: introduce minimal version-envelope/identity contract before or with T6; T7 extends strict command classification. Cost if wrong: module movement only. |
| T7 | runner client → T9/T10/T12 | Self-consistent after T6 ruling; no text-output contract and no unknown-version fallback. |
| T8 | scheduler → T9–T12 | Conflict: `StepExecutor` was consumed but never produced. Ruling: T8 defines cancellable `StepExecutor` and typed `StepExecutionOutcome`; later tasks implement it. Cost if wrong: cross-module trait refactor. |
| T9 | prepared IB → T10/T11 | Conflict: file-only result prevented server integration. Ruling: T9 creates provider-neutral `PreparedInfobase::{File, Server}` and resource lease; T11 extends prepare/test wiring. Cost if wrong: provider API refactor. |
| T10 | test steps → T11/T12 | Self-consistent when consuming provider-neutral prepared IB. |
| T11 | server provider → T13 | Add durable dirty marker under shared lock root, written atomically while holding the same lock; document supported shared-filesystem semantics. Cost if wrong: operational lock migration. |
| T12 | adapters → T13 | Conflict: one oversized TDD cycle and unsafe live side effects. Ruling: implement in internal slices (exec/CF, report, release, notify) while preserving one public task; acceptance defaults to Disabled/DryRun, Live requires trusted policy. Cost if wrong: integration DTO compatibility change. |
| T13 | whole runtime → SPPR | Conflict: external repo mutation and server restore are opt-in side effects. Ruling: finish v8-ci and automated fake/file acceptance first; SPPR/server mutation is a separate explicit gate after clean-tree checks and evidence. Cost if wrong: migration delayed, never silently applied. |

## Cross-task shared files and interfaces

| Tasks | Shared surface | Check |
|---|---|---|
| T1 ↔ T13 | `src/lib.rs`, `src/main.rs`, `src/cli.rs` | T1 shell remains stable; T13 wires implementations without changing public commands/exit meanings. |
| T2 ↔ T6/T7/T12/T13 | resolved config, policy, secrets | Static DTOs are complete before consumers; runtime probes stay behind ports. |
| T3 ↔ T8/T12 | DAG dependencies and terminal fan-in | Artifact dependencies require success; terminal dependencies accept every terminal state. |
| T4 ↔ T7/T8/T9/T11/T13 | run state, diagnostics, cleanup | Every mutation is recorded atomically; cleanup targets are typed and confined to the current run root. |
| T5 ↔ T6/T7/T9/T11/T12/T13 | process execution/cancellation/redaction | One argv-only cancellable boundary; runtime boundaries return `Result`. |
| T6 ↔ T7/T9/T11/T13 | executor paths and identity | Pinned Docker image ID and mapped paths are reused consistently. |
| T7 ↔ T9/T10/T12/T13 | v8-runner envelope/effective config | Exact `0.5.5` compatibility first; unknown contract is infrastructure failure. |
| T8 ↔ T9/T10/T11/T12/T13 | step execution and scheduler state | Stable ready order, safe retry, cancellation terminalization. |
| T9 ↔ T10/T11/T13 | prepared infobase lifecycle | Independent test copies; file payload cleanup; server leases retained to terminal state. |
| T12 ↔ T13 | publication adapters | Fake/DryRun evidence precedes any Live publication. |

## Rulings

- Ruling: work in the user-created `feat_main_v1` checkout rather than creating another worktree — user explicitly created and selected the feature branch — cost if wrong: current checkout remains occupied by the feature until integration.
- Ruling: use the ten preflight corrections above as binding execution amendments; the design remains authoritative for product behavior — cost if wrong: implementation may require rework where the original task ordering was incomplete.

## Progress

- Preflight: complete (`d239b4e..c52ffa7`, two scoped `gpt-5.6-sol/high` reviews, GO for Task 1).
- Preflight minor (deferred): Task 3 wording mentions re-export of state types before Task 4; implement Task 3 using only then-existing step/plan types.
- Task 1: fix round 1/5 (1 addressed, 0 open; commits `ab28b3c..feb6f1b`).
- Task 1: complete (commits `c52ffa7..feb6f1b`, review clean; controller verification: CLI 2/2, fmt, clippy, all targets passed).
- Task 2: complete (typed DTOs, policy-gated interpolation, static/runtime validation, and RuntimeProbe contract; focused/config and full quality gates passed).
