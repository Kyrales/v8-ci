# GitLab acceptance evidence — 2026-10-18

Project: https://gitlab.kpkrs.ru/otus/v8_ci_gitlab ; default branch `develop`.

- Pipeline 14, commit `28c20196911e524a029d02d3750e8ab8eadd0ee5`: all six jobs successful (85–90), including Release and cleanup.
- YAxUnit: 99/99 (job 86 primary trace). VA group 1: 2/2; group 2: 2/2 (downloaded job 86 Allure result JSON artifacts).
- Release: `snapshot-28c20196911e`; Generic Package ID 1 with CF and checksum. Both assets downloaded through their Release URLs.
- Downloaded CF SHA-256: `cdbace0ee8e651f8e6a931f65d283f38e462428b113b19f2259e679dc64c04d1`, matching its published checksum.
- Allure API: http://192.168.1.59:5050 ; UI: http://192.168.1.59:5252 (HTTP 200), project `develop`.
- Standard release: `build/release/v8_ci_v0_1_16.zip`; Windows CLI/GUI and Linux GNU/musl exist, all four individual checksums verified.
- Standalone deploy: `deploy-v8-ci-dockerman.ps1 -SkipBuild` after full standard build. Installed version 0.1.16, musl SHA `bd98ca1db49d0e12b4200a3254a7fc17dc7b2a74d57342062294f49ac95a6574`; backup `/srv/v8-ci-gitlab/tools/v8-ci.backup-0.1.16-20261018-152443`.
- Runner start time before/after installation: `2026-10-18T11:37:20.651386471Z` (unchanged).
- Activated image: `127.0.0.1:5051/v8_ci_gitlab-ci@sha256:a703d277dfb62bb510d3dc502887eda6a1d660f97a8c5b494452c45b3960cb5e`.
- Rebuild without activation during pipeline 14: unique tag and digest `46d4af3cd47f4de3e599d42a7cfd57201c57e167a720798f4fec498e668a18db`; old active digest still inspectable, pipeline completed successfully.
- Local EDT copy: `v8-runner init`, then `v8-runner build` succeeded for all three source sets after setting the ignored local overlay's infobase user to empty for the new blank infobase.
- Rust: 548 passed, 4 ignored, 32 suites. Known Windows Ctrl-Break integration test excluded after two failures; this limitation is not a green test result. After the API URL correction, all 54 release/integration tests passed. Formatter check passed.
- Original `otus_JenkinsExample_EDT`: clean, GitHub origin unchanged. Independent copy: GitLab origin only.
- Two SOL high review rounds: tag release routing, API auth/reconcile, runner activation locks, binary rollback, API base path, unique Docker tags and image predecessor labeling reviewed and corrected. Additional review found stale handoff paths across shell jobs; fixed by `GIT_STRATEGY=empty` in project `74c194d`.

Feature/tag routes and live acceptance of the final continuation workspace change remain in progress; pipeline 15 verifies that change. No completion claim for those checks yet.
