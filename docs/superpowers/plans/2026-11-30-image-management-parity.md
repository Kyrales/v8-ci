# Server Image Management Parity Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal:** Restore the agreed SSH image management behavior on Current PC and make selected images actually usable with independently selected profiles.
**Architecture:** Share card/search rendering, preserve transport-specific actions. Store a project WorkingImage and PreviousImage, reuse durable application/recovery; pass a CLI image override without rewriting YAML.
**Tech Stack:** C#/.NET 10 WPF, Rust/clap, Docker CLI, xUnit.
**Spec:** docs/superpowers/specs/2026-11-30-image-management-parity.md

## Global Constraints
- One selected image per project/configuration; preferences in ~/.v8-ci/local-images.json.
- Native and Sonar executors and existing continuation identities are not changed.
- Old pending checkpoints recover through the existing algorithm; no push or unsolicited process termination.
- Standard build-release.ps1 release and all four binary checksums must pass.

## Review Focus
- Multiple old profile bindings: migrate only a single unambiguous image.
- Tag changes during selection/build: reject mismatched IDs; preserve old selection.
- Native profile and continuation: never override executors or frozen handoff identity.
- GUI restart or failure after promotion: reconcile the new project selection atomically; keep previous image protected.
- Empty search, long names and hidden active image: selection persists, layout remains usable at 1024/1366/2560.

### Task 1: Project selection and actual execution
**Files:** Servers/LocalImageSettingsStore.cs; Docker/LocalImageBuild.cs; Docker/LocalImageApplication.cs; Docker/LocalImageCatalog.cs; Execution/CommandBuilder.cs; Views/RunViewModel*.cs; src/cli.rs; src/lib.rs; src/config/model.rs.
**Interfaces:** LocalImagePreferences.WorkingImage/PreviousImage: LocalImageBinding?; LocalBuildTarget.ProjectSelection: bool; LocalApplyCheckpoint.ProjectSelection: bool; LocalImageCatalog.SelectAsync(owner,desktop,key,image,ct): Task; CLI --execution-image.
- [x] Add failing tests: two Docker profiles receive same selected image; native and continuation do not; old binding migration; tag mismatch rejected; interrupted application and rollback preserve selection.
- [x] Run targeted xUnit and Rust CLI/config tests, observe failures.
- [x] Implement project selection, protected previous image, backward-compatible checkpoint recovery and CLI override before config resolution/snapshot.
- [x] Run tests green, including Rust override parsing, native preservation and initial snapshot.
- [x] Commit only this task files.

### Task 2: Shared image list and Current PC actions
**Files:** Views/ServersView.Local.cs; Views/ServersView.Maintenance.cs; Views/ServersView.ImageList.cs (new); Views/ServersView.ImageBuild.cs.
**Interfaces:** shared RenderImageRow(ServerImage,bool,string,params Button[]): Border; RenderImageSearch(string target,IReadOnlyList<ServerImage> images,Func<ServerImage,Border> render,Func<ServerImage,bool>? primary=null): void.
- [x] Add tests asserting same active-card visuals/full ID in both transports, search by tag/ID, no-result text and no selection mutation; registry default/persistence, use/rollback controls and busy protection.
- [x] Run tests red, implement using the existing SSH card layout, retain transport-specific actions and collapsed secondary images.
- [x] Connect Current PC use/rollback/build actions to task 1; card/Run summary and registry host resolve the same project selection.
- [x] Run component tests and render 1024/1366/2560 views; inspect rendered files.
- [x] Commit owned files.

### Task 3: Review, acceptance and release
**Files:** docs/superpowers/reviews/2026-11-30-image-management-parity.md.
- [x] Independent plan review before implementation; fix findings in this plan.
- [x] Independent implementation review twice; correct findings and rerun affected checks.
- [x] Read-only live Docker catalog/selection test with isolated preferences; verify no changes to working project/YAML or images.
- [x] Run relevant GUI regression, Rust tests, then build-release.ps1 after GUI exits.
- [x] Packaging tests, all binary hashes and archive. Record actual outcomes and limitations; no push.

## Self-review
All agreed differences map to tasks 1/2. Five review-focus cases have explicit tests. Existing bindings and checkpoints are preserved; no all-profile YAML rewrite or new dependency. User requested plan → review → implement in this chat, so continue inline after review.

## Plan review corrections (before implementation)
- Task 1 also changes src/gui_preflight.rs: add execution_image to StagedPreflightRequest and apply before resolution. Test staged validate/initial run agree, continuation ignores changed project selection.
- Checkpoint adds ProjectSelection=false by default plus PreviousWorkingImage and PreviousProjectImage; commit/restore/reconcile compare and restore the entire WorkingImage/PreviousImage pair. Old checkpoints retain existing behavior.
- Override runs before normal policy validation; tests cover denied image, native, mixed/Sonar-only pipeline and immutable-ID rollback without FindTagAsync.
