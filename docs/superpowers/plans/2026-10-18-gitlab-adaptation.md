# GitLab adaptation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Перенести рабочее GitFlic-поведение `v8-ci` и EDT pipeline в независимый GitLab-проект `otus/v8_ci_gitlab`, сохранив staged-run, Allure, release и cleanup.

**Architecture:** `v8-ci` получает симметричный GitLab CI-context и GitLab release publisher. Копия EDT-проекта содержит GitLab YAML с теми же стадиями и handoff-контрактом, а GitLab Runner, Docker Registry и отдельный Allure Docker Service работают на `dockerman` с общим durable state для continuation jobs.

**Tech Stack:** Rust, clap, reqwest, serde, GitLab CI YAML, Docker Compose, 1C:EDT, v8-runner, Allure Docker Service.

**Spec:** `docs/superpowers/specs/2026-10-18-gitlab-adaptation-design.md`

## Global Constraints

- Исходный checkout `F:\1C\Projects\otus_JenkinsExample_EDT` не изменяется.
- Новый проект находится в `F:\1C\Projects\v8_ci_gitlab` и использует `https://gitlab.kpkrs.ru/otus/v8_ci_gitlab`.
- GitLab pipeline повторяет GitFlic stages, commands, handoff, cleanup и exit-code semantics.
- Continuation jobs выполняются на одном runner и видят общий durable state; prepared база не передаётся artifacts.
- Docker target для мутаций: `dockerman`, `192.168.1.59`; развёртывание и обновления согласованы пользователем; операции выполняются с pinned SSH и rollback-планом.
- Allure storage проекта отделён от `sppr-allure` на `192.168.1.145`.
- Секреты не помещаются в репозитории, YAML или compose-файлы.
- GitLab Linux policy получает собственные POSIX roots, `runner_instance_id` и `allowed_env`.
- Runner использует shell executor в контейнере, `concurrent = 1` и mounts `/srv/v8-ci-gitlab/{work,state,exports,locks,tools}`.
- В GitLab default branch устанавливается `develop`; только `develop` и tag
  маршруты публикуют release, feature/test branches публикуют проверки и
  Allure без CF/Release.
- CI image собирается на `dockerman` из текущего checkout через операторский
  update-script, публикуется в локальный registry по digest и имеет проверяемый
  rollback на предыдущий digest.

## Review Focus

- GitLab tag mismatch и missing CI variables — тесты context должны fail closed.
- GitLab project paths with nested namespace — project identity и URL должны нормализоваться как GitFlic.
- GitLab API 409/404/redirect/ambiguous responses — release publisher не повторяет неоднозначную мутацию.
- Continuation on a different runner or missing durable state — pipeline завершается инфраструктурной ошибкой.
- Allure API/UI unavailable — report outcome и notification остаются типизированными, cleanup выполняется.
- Source EDT config without GitFlic stages — copied project must define all required routes before validation.

### Task 1: GitLab CI context

**Files:**
- Modify: `src/ci_context.rs`
- Modify: `src/cli.rs`
- Modify: `src/lib.rs`
- Test: `tests/config.rs`

**Interfaces:**
- `CiContext::from_gitlab(get) -> Result<CiContext, CiContextError>`.
- `CiContextSource::Gitlab` accepted by validate/run/continue.
- `resolve_ci_context` dispatches GitFlic and GitLab without changing GitFlic behavior.

- [x] Write failing tests for branch, tag, missing variables, mismatched tag, nested namespace, optional actor, `CI_PIPELINE_URL` and project-origin validation.
- [x] Run `cargo test --test config ci_context` and confirm failure.
- [x] Implement GitLab variable mapping and CLI dispatch.
- [x] Apply GitLab to `ManagedCiEnv` ref-slug generation and the GitFlic-compatible test-exit adaptation where required by cleanup continuation.
- [x] Run targeted tests and then `cargo test --lib --tests`.

### Task 2: GitLab release/package publisher

**Files:**
- Create: `src/integrations/gitlab.rs`
- Modify: `src/integrations/mod.rs`
- Modify: `src/composition.rs`
- Modify: `src/config/model.rs`
- Modify: `src/config/validate.rs`
- Modify: `src/config/snapshot.rs`
- Modify: `src/planner.rs`
- Modify: `src/steps/make_cf.rs`
- Test: `tests/release_and_integrations.rs`
- Test: `tests/config.rs`, `tests/planner.rs`

**Interfaces:**
- `GitLabPublisher` implements `ReleasePublisher` using GitLab Releases and Generic Package Registry API.
- Raw config section `release.publish.gitlab` contains API origin, project identity, token, registry token, publish mode, timeouts and retention equivalent to GitFlic.

- [x] Add failing contract tests for dry-run, exact Generic Package paths, CF/checksum upload, Release reconcile, tag route, 409 ambiguity and snapshot retention 5.
- [x] Implement bounded authenticated GitLab requests and redacted config validation.
- [x] Wire publisher selection by `CiProvider::Gitlab` while leaving GitFlic selection unchanged.
- [x] Replace GitFlic-only release configuration, planner publication mode, Allure project derivation, cleanup exit mapping and CF naming fallbacks with provider-neutral selection; preserve GitFlic output byte-for-byte. Cleanup test-exit parity verified by RED/GREEN regression in 731768b.
- [x] Run integration tests with local HTTP fixtures and verify no secret appears in evidence/logs.

### Task 3: Independent EDT GitLab project

**Files:**
- Create: `F:\1C\Projects\v8_ci_gitlab` from the current project tree/history.
- Create: `.gitlab-ci.yml`
- Modify: `v8ci.yaml` to add `ci-linux`, `ci-develop`, `report.publish`, `release.publish`, `notify.send` and the project’s `Поступление1`/`Поступление2` VA routing.
- Create: `v8-ci-policy.yaml` with Linux managed-state/export/lock/tool roots and GitLab/Allure allowed environment names.
- Create: `doc/ci-process-gitlab.md`
- Create: `tools/ci/GITLAB-RUNNER.md`

- [x] Clone the exact recorded source SHA into `F:\1C\Projects\v8_ci_gitlab`, exclude `.env`/tokens and build state, set only the new GitLab remote, then verify original status and remote remain unchanged.
- [x] Create and push `develop` in the new project and set it as GitLab default
  branch before enabling release rules; verify the project URL and remote point
  only to `otus/v8_ci_gitlab`.
- [x] Port GitFlic Linux YAML stages/rules to GitLab syntax and use `--ci-context gitlab`, including `notify_send*`, three cleanup routes, `needs` and exact handoff names; document AI-review as excluded and do not add an `AI_REVIEW_REQUESTED` exclusion that could create an empty pipeline.
- [x] Keep `GIT_STRATEGY: empty`, handoff artifact names, `ci-linux`/`ci-develop`/tag routes and cleanup semantics identical.
- [x] Set GitLab project default branch to `develop`; add explicit rules proving
  that only `develop` and tags reach release jobs and that feature/test branches
  cannot publish CF or Release.
- [x] Add project-local operator documentation for variables, protected secrets, runner tag, Allure URL and Linux policy roots.
- [x] Run YAML lint/CI config validation and staged validation: the actual Linux bootstrap executes `v8-ci validate --staged --through v8.test.va --ci-context gitlab` with authoritative CI variables (pipeline 14 job 85 passed), supplementing synthetic context unit tests. This replaces the Windows-local staged invocation, which cannot validate Linux runtime policy paths.

### Task 4: Docker infrastructure on dockerman

**Files:**
- Create on `dockerman`: compose project for GitLab Runner, Docker Registry and `v8_ci_gitlab` Allure.
- Create in project: `tools/ci/docker-compose.gitlab.yml` and `.env.example` without secrets.
- Create in project: `tools/ci/DOCKERMAN-GITLAB.md`.
- Create in project: `tools/ci/update-gitlab-ci-image.ps1` (or a documented
  equivalent wrapper) plus its smoke/contract test.

- [x] Perform read-only discovery of ports, routes, storage and existing services.
- [x] Before mutation, present exact Plink commands, backup paths, expected effects and rollback; obtain confirmation for `dockerman`.
- [x] Install the pinned `v8-ci` binary, Linux policy and CI image before enabling the registered (initially paused) runner; record SHA-256/digest.
- [x] Implement the update script so it transfers the current checkout to
  `dockerman`, builds and smoke-tests the CI image there, pushes it to the local
  registry, records digest and previous digest, and supports one-command
  rollback; never expose tokens in the build context.
- [x] Create isolated registry storage and Allure project storage; deploy healthchecks and restart policies. Registry and Allure API/UI are healthy on dockerman; Allure bind ownership is 1000:1000, UI healthcheck uses Node.
- [x] Register a shell-executor runner container with `concurrent = 1`, unique tag, `runner_instance_id` and persistent mounts `/srv/v8-ci-gitlab/{work,state,exports,locks,tools}`. Runner ID 1 is online and paused until the CI image is ready.
- [x] Verify container health, logs, ports, registry pull/push and Allure API/UI health.
- [x] Verify GitLab project variables and protected refs through the GitLab
  API/UI, including immutable image digest and protected release credentials.

### Task 5: End-to-end validation and release build

**Files:**
- Modify: `docs/superpowers/specs/2026-10-18-gitlab-adaptation-design.md` with final evidence.
- Modify: `docs/superpowers/plans/2026-10-18-gitlab-adaptation.md` with completed checks.
- Create: `deploy-v8-ci-dockerman.cmd` and `.ps1`, mirroring the existing 145 deploy helper with pinned dockerman SSH, musl binary, version/SHA checks, atomic replacement and rollback.

- [x] Run Rust formatter, unit/integration tests and GitLab context contract tests. 548 passed, 4 ignored; excluded Windows Ctrl-Break test documented in acceptance evidence.
- [x] Run local EDT validation/build using the copied project configuration. Local blank infobase uses an ignored v8project.local.yaml user override; build/local-edt-build-retry.log confirms all three source sets loaded.
- [x] Execute the GitLab feature branch and protected tag pipeline; record exact pipeline IDs, SHA, jobs, Generic Package files, Release links, Allure project/report ID and cleanup result.
- [x] Set/verify GitLab default branch `develop`; run a feature branch and prove no
  Release/CF publication, then run `develop` and a tag and prove release files,
  checksums and Release links exist.
- [x] Run the image update script from the current PC, verify registry digest,
  runner pull and rollback to the previous digest.
- [x] Verify source checkout status and remote SHA separation. Original checkout clean with its GitHub remote; copy has only the GitLab origin.
- [x] Run `F:\1C\Projects\v8-ci\build-release.ps1` from the v8-ci root and verify standard `build\release` outputs. Evidence: build/release-final.log; complete 0.1.16 outputs verified.
- [x] Run `deploy-v8-ci-dockerman.ps1`, verify installed version/SHA, backup paths and unchanged runner start time. Tested with -SkipBuild after the standard release build; installed final musl SHA bd98ca1db49d0e12b4200a3254a7fc17dc7b2a74d57342062294f49ac95a6574; backup suffix 20261018-152443; runner start time unchanged.

### Review evidence (2026-10-18)

- First final review: `gpt-6-sol/high`; confirmed job-token header and image-variable mismatch, snapshot cleanup and tag reconciliation gaps. Corrected locally.
- Local HTTP fixture now verifies package upload authentication, tag reconciliation by commit, Release asset links and deletion of old Release/tag/exact Generic Package ID. It does not substitute for a real GitLab pipeline.
- Registry and Allure API/UI are healthy on dockerman; runner ID 1 is online. GitLab default branch is develop, version tags are protected, release token is project-scoped and protected. CI image a90532d946fe22e5ed8514361d54a570e2899d23fc3f95c3dfed4e94421dc4fb is activated; rollback to ebcb92834a49c818699c879cdd769f5f80f9edd830a059292ac69ac63de6b123 and restoration were verified. Real pipeline acceptance is in progress.

- Additional SOL/high review rounds found missing tag publication and activation/deploy races; corrected in project commits 2f5c148, 071b373, 15c1506 and v8-ci ca7f80c. Regression config/continuation/release suites: 139 passed. GitLab job-name handoff regression corrected with RED/GREEN evidence in 99a5fba. Runtime acceptance continues after pipeline 13.

- 2026-10-18: full Rust suite 548 passed, 4 ignored (32 suites); pre-existing Windows Ctrl-Break integration case excluded after two failures. Subsequent GitLab URL regression and complete publisher suite: 54 passed. Pipeline 13: prepare, YAxUnit 99/99, VA 2/2 + 2/2, Allure published; Release 404 traced to CI_API_V4_URL path join and fixed in 8323038. Cleanup retry job 84 released resources. Unique image tags added in project 28c2019 after live retag invalidated the old RepoDigest.

- 2026-10-18 final updater smoke: unique tag 0.1.16-28c20196911e-91b0b039500c, activated digest a703d277dfb62bb510d3dc502887eda6a1d660f97a8c5b494452c45b3960cb5e. Concurrent non-activating rebuild during pipeline 14 produced 46d4af3cd47f4de3e599d42a7cfd57201c57e167a720798f4fec498e668a18db; prior digest still inspectable. Build predecessor output renamed previous_built; setter previous remains active rollback target. Standard release build and actual standalone deploy succeeded; local EDT build succeeded. GitLab CI lint valid=true, no errors/warnings.

Continuation jobs use GIT_STRATEGY=empty rather than preserving the shared shell checkout: GitLab clears stale handoff outputs before restoring the needed artifact. Durable run state remains under /srv/v8-ci-gitlab/state, outside the checkout. This GitLab-specific adaptation follows the documented artifact-only job strategy and prevents output-path collisions between interleaved pipelines. See https://docs.gitlab.com/ci/runners/configure_runners/#git-strategy . Project fix 74c194d; live acceptance pipeline 15.

- Develop pipeline 15 all six jobs passed on 74c194d; feature pipeline 16 all five jobs passed, with no release job and no added package/Release. Raw VA artifacts show 2/2 per group. Test branch removed as requested. Tag v1.0.41.3 pipeline 17 pending completion. Final provider ambiguity fix e42df6d passed 140 regression tests and SOL high re-review. Standard release rebuilt; final deploy waits for pipeline 17 before mutation.

- Tag pipeline17 jobs102–105 all passed; Release v1.0.41.3 CF/checksum downloaded with verified SHA468334914e2e4fb6650d45788f98efd36efb5bd5d066de201a9ca9357df34ff2. Final binary189028eba7aa5ef90ed0b971143a9e48598d4780d3314984c8f98673946d4169 installed after real pipeline drain; newimage66a3af8add098972fe06618c890c1aeb6fa9b2dd8aaed40449af09a33748a691 activated. Final develop18 is running on fd5a78f.

## Completion — 2026-10-18

All tasks above completed. Final pipeline18 jobs106–111 success on final binary189028... and image66a3...; CF/checksum downloaded and verified, Allure report5 retained, cleanup resources released with zero sweep failures. Project origin/develop equals37a6e41 (docs-only successor of tested fd5a78f). Feature16 and tag17 successful; test branch removed as requested. Two SOL high rounds completed with fixes and follow-up review closure. Final release archive includes updated0.1.16 changelog and all four verified binaries. Evidence: docs/gitlab-acceptance-2026-10-18.md. Known Windows Ctrl-Break case excluded; optional Telegram disabled because credentials were not supplied.


### Task 6: Separate shared infrastructure (approved 2026-10-18)

- [x] Split canonical shared Compose/Dockerfile into tools/docker in v8-ci; keep project Compose Allure-only and document existing compatible mounts.
- [x] Update standalone deployment runner name and docs; validate both Compose files and PowerShell syntax.
- [x] Commit prepared configuration; pause/drain runner, back up deployment, migrate only runner/registry to stack v8-ci and restore prior pause state.
- [x] Verify stack membership, exact registry digest, Allure history, deploy helper and a real develop CI pipeline; record evidence and commit completed checklist.

### Task 7: Registry2 and readable image tag (approved 2026-10-18)

- [x] Add a regression check for tagged activation and drain ordering; adapt existing image scripts and docs.
- [x] Back up shared deployment; enable authenticated LAN registry and persistent runner client credentials; retain data and loopback.
- [x] Give the user exact NPM settings; wait for their manual setup without changing NPM.
- [ ] Push/pull registry2.kpkrs.ru/v8_ci_gitlab-ci:0.1.16, activate CI variable, run develop pipeline and record evidence; commit completed checklist.
