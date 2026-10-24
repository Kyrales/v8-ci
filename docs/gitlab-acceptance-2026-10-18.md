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

Pipeline 15 (jobs 91–96), commit 74c194d84554608e4a31a247dcab1fb80232f819: all six jobs successful with clean continuation workspaces. Downloaded snapshot CF checksum matches da5446e71b7617ce0d173361521aac9ce8aa485f6170fe6748acb1abae6be2b4.

Feature pipeline 16 (jobs 97–101), same commit: all five jobs successful; no CF/Release job and release/package counts unchanged (2). Allure project ci-gitlab-acceptance created. Branch removed locally and remotely after acceptance at the user's request.

Tag pipeline 17 for annotated v1.0.41.3 completed successfully; detailed asset verification follows below.

Final review provider ambiguity fix e42df6d rejects both release providers before reading credentials. RED/GREEN test verified; config 54 + continuation 32 + publisher 54 = 140 passed. Standard release rebuilt after the source fix. Updated image 66a3af8add098972fe06618c890c1aeb6fa9b2dd8aaed40449af09a33748a691 built and smoke-tested, subsequently activated after tag completion.

Latest report endpoints verified for develop and ci-gitlab-acceptance: Allure summary shows 102 passed, 0 failed/broken. Raw job 92/98 artifacts independently confirm two passed VA cases in each group. YAxUnit CLI summary is 99/99; report normalization is reported separately rather than inferring raw counts from the Allure total. SOL high re-review confirmed e42df6d closes provider ambiguity with no new findings.


Tag pipeline 17 for annotated v1.0.41.3: all four jobs 102–105 succeeded, including make.cf, release.publish and resource cleanup. Release v1.0.41.3 assets 1_0_41_3.cf (19,943,558 bytes) and checksum downloaded through Release links, matching SHA-256 468334914e2e4fb6650d45788f98efd36efb5bd5d066de201a9ca9357df34ff2.
Final binary installed after automatically waiting for tag17: SHA 189028eba7aa5ef90ed0b971143a9e48598d4780d3314984c8f98673946d4169, backup suffix 20261018-154221, runner start time unchanged. Final image 66a3af8add098972fe06618c890c1aeb6fa9b2dd8aaed40449af09a33748a691 activated, previous active a703d277dfb62bb510d3dc502887eda6a1d660f97a8c5b494452c45b3960cb5e retained. develop HEAD/origin fd5a78f38a9d56bf633fa964ef64eb44fea849c0; final pipeline18 verifies installed artifacts.


Allure develop report history verified through API: reports 1,2,3,4 retained with latest alias. Project docs-only rollback wording commit37a6e41 pushed with ci.skip while pipeline18 tests executable candidate fd5a78f; code, YAML and Docker files are unchanged between those commits. Both final SOL high reviewers confirmed the last source correction closes P2 with no new confirmed blocker.

## Final result

Pipeline18 https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/pipelines/18 completed successfully on fd5a78f38a9d56bf633fa964ef64eb44fea849c0; all jobs106–111 succeeded with the final installed binary and image. Release snapshot-fd5a78f38a9d assets downloaded, CF SHA bfd79d22a5b6d1a8e623aef68bb1e711a47b92e21eb33a5928a3d0ff1cd81040 matches checksum. Cleanup111 confirmed resources released and sweep failed=0. Allure develop report5 and latest available; earlier history retained.

Final project HEAD/origin develop37a6e41a72c0b1c9e7cdd7bc66ee771c2a944589 differs from tested fd5a78f only in rollback documentation. Only develop branch remains; annotated v1.0.41.3 and generated snapshot tags retained. Runner1 online, paused=false, locked to project, no untagged jobs. GITLAB_API_TOKEN masked/protected; .env and local overlay untracked. Original source checkout remains clean. All plan tasks complete with the explicitly recorded Windows Ctrl-Break test limitation and optional Telegram integration disabled without credentials.


## Shared infrastructure acceptance and release token update

Approved split completed on dockerman (192.168.1.59): stack `v8-ci` runs `v8-ci-runner-1` and `v8-ci-registry-1`; stack `v8-ci-gitlab` runs only Allure API/UI. Configuration paths are `/srv/v8-ci/deployment/compose.yaml` and `/srv/v8-ci-gitlab/deployment/compose.yaml`. Legacy data binds remain unchanged. Backup: `/srv/v8-ci/backups/stack-split-20261018`; runner configuration in this backup contains credentials and is root-only. Allure containers were not restarted, and reports 1–6 plus latest remain accessible. Current latest report: 102 passed, zero failed/broken.

Control pipeline20 https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/pipelines/20 succeeded on 36e4b919d7c22e5a351254fefac32ef1cccefd81, with jobs112–117 successful. Project origin/develop b69b54c contains only documentation corrections after this tested commit. Shared deploy helper completed successfully (`build/deploy-shared-stack.log`); installed musl SHA remains 189028eba7aa5ef90ed0b971143a9e48598d4780d3314984c8f98673946d4169. The standard release build completed successfully with both Windows executables, GNU/musl binaries, checksums and build/release/v8_ci_v0_1_16.zip. Two SOL high review rounds found two stale documentation statements; both corrected, second review reports no confirmed P1/P2 issues.

Image cleanup removed five explicitly identified obsolete CI images from dockerman's Docker daemon and the superseded v8-ci-gitlab-runner tag. Six images remain: active CI image66a3af8add09, base v8_ci_gitlab-ci:0.1.16, shared v8-ci-runner:18.5.0, registry:2.8.3, Allure API2.44.0 and UI7.0.0. Registry history was retained; this cleanup did not delete manifests or run registry garbage collection. Active CI digest remains 66a3af8add098972fe06618c890c1aeb6fa9b2dd8aaed40449af09a33748a691. For rollback to the old combined Compose, first restore the old runner tag from v8-ci-runner:18.5.0.

At the user's explicit request, release bot user4 (`v8-ci-release`) now has one active non-expiring token: token5, expires_at=null, scope api, project Maintainer40. GITLAB_API_TOKEN remains masked/protected and was updated; the token is also stored as GITLAB_RELEASE_TOKEN in the ignored local project .env. API identity/project and Releases access verified after restoring the global require_personal_access_token_expiry=true setting. Old token2 and intermediate tokens3/4 were revoked. Existing GitLab API defaults assigned expiry when the parameter was omitted; explicit expires_at:null with the expiry requirement temporarily disabled produced the required result. No token values were committed or printed. Runner authentication was not changed.
## Registry2 domain and readable tag acceptance

User manually created NPM Proxy Host28 registry2.kpkrs.ru ->192.168.1.59:5051,
certificate52 (npm-52), SSL forced, Access List3 Local Network Only. Read-only
inspection confirmed deny all with allowed LAN/VPN and existing public hairpin
address rules; no NPM mutations performed by the agent. Existing registry.kpkrs.ru
continues to route to server135 unchanged. HTTPS trust validation succeeded.
Anonymous /v2/ returns401; authenticated catalog200, repository v8_ci_gitlab-ci.
External source-IP denial was verified from configured ACL, not from an independent
outside-network client (web tool could not access the endpoint).

Dockerman Compose now enables registry htpasswd authentication, retains loopback
5051 and publishes192.168.1.59:5051. Root-only auth/client config is outside Git;
runner has a read-only Docker config mount and DOCKER_CONFIG. Registry healthcheck
uses / to avoid repeated expected401 warnings. Backup original shared Compose:
/srv/v8-ci/backups/registry2-20261018/compose.yaml. Registry data was not moved.

Published registry2.kpkrs.ru/v8_ci_gitlab-ci:0.1.16 and verified host push/pull,
runner-container pull and v8-ci --help smoke. Content identity unchanged66a3af8...
GitLab V8_CI_IMAGE now contains the clean tag without @sha256. Old local127.0.0.1
image tag removed after pipeline finished; new registry2 tag and rebuild base kept.
Docker internal digests and SHA checks remain in place for integrity.

Pipeline23 https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/pipelines/23 on
3839ed0963579c707d7c1d111df9521807660456 succeeded, all jobs118–123 success.
YAxUnit99/99; VA1 and VA2 succeeded; Allure latest102passed0failed/broken;
cleanup123 confirmed resources released, sweep examined39 skipped39 failed0.
Project bbdb085 is a docs-only successor, pushed with ci.skip.

Activation regression RED: old setter rejected ImageReference; GREEN: new setter
passed clean tag publication after drain, raced-pipeline refusal, unrelated-secret
selection and lock/pause restoration. Both PowerShell scripts parse without errors;
Compose config validation passed. Two SOL high reviewers found no confirmed runtime
P1/P2; one stale digest instruction was corrected in doc/ci-process-gitlab.md.
Image build helper defaults to registry2 and activates a clean tag only after drain,
preserving rollback contents when replacing an active tag. GUI build/push workflow
and its current limitations documented in docs/registry2-gui-workflow.md.

User requested bounded disk use: compared145 timers with dockerman and added
v8-ci-state-retention.service/timer, clean --older-than24h --root-id primary at
06:00/18:00 MSK. Dry-run and real service run completed examined39 removed0 skipped39
failed0, Result=success ExecMainStatus=0. Active/nonterminal runs are skipped.
Allure retains25 reports; snapshots5; GitLab handoffs expire1h. clean does not prune
Docker images, BuildKit cache or registry layers. Disk165GB:18GBused139GBfree;
registry3.6GB, BuildKit cache4.8GB(423MBreclaimable). No scheduled registry GC or
Docker prune; frequent future image rebuilds need their own retention policy.
Final standard release build completed successfully (build/release-registry2-final.log), Windows CLI/GUI plus Linux GNU/musl files present and all four SHA-256 files verified. Archive build/release/v8_ci_v0_1_16.zip refreshed with the current changelog. Final live API: pipeline23success; runner1online paused=false.
