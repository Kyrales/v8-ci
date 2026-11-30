# Review: unified run image selection

Plan: ../plans/2026-11-30-unified-run-image-selection.md

Sol High reviewed plan and implementation. Corrected: per-project+configuration/server identity; immutable ID pinning; protect saved choices even with GitLab enabled; digest matching; no latest/last-built fallback; preserve prior result on profile refresh; restore confirmed selection after failed check; cancellation/stale owner guards; provider read failure before dispatch does not become unknown launch; provider summary reads actual variable without fallback.

Verification:
- Initial test run failed because ServerRunImages was absent; red log build/run-images-red.log.
- Targeted tests: 120 passed, build/run-images-final.log.
- Real Docker Desktop catalog and isolated preference selection: 2 passed, build/run-images-live-desktop.log; existing images unchanged.
- Fake SSH selection checks success / incompatible / retagged, store round-trip and project/configuration isolation included.
- Standard release in progress; no new real full CI pipeline run or real GitLab variable mutation performed.
- Additional remote navigation/polling regression suite: 29 passed, build/run-images-navigation-final.log. Stale response cannot replace user-operation status.
- Release completed: build/run-images-release.log; Windows EXEs + GNU/musl SHA256 all match; packaging 4/4 passed (build/run-images-packaging.log). Includes previously pending policy-grants changes. Source commit 904b0dc; no push.
