# Image management parity review and execution record

Date: 2026-11-30. Branch: feature/14_docker_remote.
Spec: ../specs/2026-11-30-image-management-parity.md
Plan: ../plans/2026-11-30-image-management-parity.md

## Decisions
- One WorkingImage per project/configuration in %USERPROFILE%/.v8-ci/local-images.json; no all-profile YAML rewriting. Profile continues to select infobase/tests/licensing.
- Added --execution-image for fresh run/validate/plan; initial staged snapshot freezes it, handoff continuation/cleanup reject an override. Sonar and native executors are unchanged.
- Existing policy has environment/mount constraints, not an image-name allowlist. Existing resolution/validation still runs after override; new test proves a denied mount remains denied.
- Old profile bindings migrate only when they identify one unambiguous image. Old pending application checkpoints retain their original profile/YAML recovery algorithm.
- Project application uses the original durable promotion protocol but no YAML journal. WorkingImage/PreviousImage are checkpointed as a pair; rollback uses immutable ID if the old tag was replaced.
- Lists share SSH card rendering and search; transport actions remain separate. Current PC gains selection, rollback, registry editing, full ID and matching current-image highlighting. Local secondary images remain collapsed until searched/expanded.

## Independent reviews and corrections
1. Plan review: added staged preflight, checkpoint pair and policy/Sonar/native/immutable rollback tests.
2. First code review: excluded unsaved YAML from project image application; explicitly rejected staged continuation/cleanup overrides.
3. Second code review: removed unsupported identity flags from plan; preserved foreign YAML recovery; made readiness and launch recheck selected image across GUI instances, including after operation reservation.
4. Final review: preceding findings closed; no further material blockers in reviewed code.
5. Self-review broadened foreign-recovery tests to Prepared/Promoted/Committed and updated old UI test doubles to RunImageSummary and current navigation labels.

## Verification
- Rust: lib 128 passed, 3 ignored; config integration 70 passed; execution-image tests 5 passed.
- GUI targeted: storage/legacy recovery 26; command/project recovery/search 31; subsequent regression 56. Final foreign recovery/UI subset 8; readiness/UI subset 3. All these targeted runs passed.
- Live Docker catalog and selection: 2 passed, isolated temporary user preferences, no image modification and no working-project YAML writes.
- WPF rendering inspected at 1024/1366/2560; render files in build/image-parity-review/.
- Standard build-release.ps1 succeeded; four release binaries and SHA-256 files verified, packaging 4 passed, archive v8_ci_v0_1_24.zip produced.
- Broad GUI results and targeted reruns are recorded below.

## Commits
- 84cf858: project-wide selection and CLI execution/recovery.
- 7cff85a: shared image list presentation/actions/search.
- 6263ccf: recovery selection remains visible while execution is blocked.
- No push.

## Final broad regression assessment
- Broad GUI run: 1217 passed / 1219 total. The two failing cases asserted the former RunTargetSummary test double and former per-profile binding after confirmation of an external rebuild. Both expectations were migrated to RunImageSummary/WorkingImage and rerun: 3/3 passed (build/image-parity-readiness.log). No unresolved production failure remains from this run.
- Added Prepared/Promoted/Committed recovery with foreign recovery packets: 8/8 passed with UI visibility checks (build/image-parity-foreign-recovery.log).
- Final display/recovery check: 6/6 passed, including keeping the recovery card visible while execution remains blocked (build/image-parity-recovery-display.log).
- Final CLI override tests: 5/5 passed, including normal plan argument parsing and preservation of host mount policy.
- The entire long GUI suite was not rerun again after these test-only corrections; affected cases were rerun directly. Product recovery-display change was also covered by its 6 targeted tests.

## Final release verification
- Standard build-release.ps1 rerun after the final production fix: exit 0, build/image-parity-release-final.log.
- Final packaging checks: 4/4 passed, build/image-parity-packaging-final.log.
- All four standalone binary SHA-256 values match their checksum files. Archived Windows GUI matches the standalone release EXE.
