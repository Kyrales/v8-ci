# History, failed run finalization, and image navigation verification

## Changes

- History details show the saved main Docker image from `run.json/cleanup_access/canonical/executor`, never current profile settings. Missing old metadata is explicitly unavailable.
- Branch, start date, duration and total registered artifact size (decimal MB) use labeled fields.
- Unsafe graph preparation drains active workers and records attempts, terminal stage states and logs before moving the run to cleanup-pending. Preserve the primary worker failure as well as cleanup uncertainty. Composition does not prematurely close the lifecycle when workspace cleanup fails.
- Pending workspace finalization freezes elapsed time. GUI treats a stopped invocation or persisted terminal exit as stopped, including older cleanup-pending journals whose stages incorrectly remain running. Old missing durations use the last available stage-log modification time, an estimate rather than a reconstructed exact completion timestamp.
- Local and SSH image lists share one compact top back button and action bar. Removed footer back buttons. A scoped high-contrast vertical scrollbar fills the remaining viewport; search resets the list to the top. Existing build-log viewport helper is reused.

## Diagnosis of 56c36228-96b3-45b5-95b8-a9db8156d10f

- Docker Desktop API log confirms volume creation at 09:20:41.667–09:20:41.672 Moscow time. Volume still exists with the recorded ownership labels. The CI image is present.
- The saved prepare workspace remained at intent. Exact original control-process failure was lost by the old graph error handling; logs do not prove why the CLI failed to confirm creation. Do not attribute this to image removal, licenses, or an unhealthy database.
- Reproduced the secondary failure with an unsafe prepare worker: `Store(NotRunning { operation: "record attempt" })`. Regression test now passes, including primary failure retention and terminal states.
- Read the original failed run using the current GUI reader: stages are interrupted, elapsed time stops at approximately 1:36 (latest stage log). Their clocks remain unchanged when evaluated one hour later.

## Real run using the same image

- Run: `96719a3e-d0df-42af-ad4d-d1641dcbf354`.
- Project: `F:\1C\Projects\v8_ci_gitlab`, profile `file`, pipeline `ci-local`, Docker context `desktop-linux`.
- Image: `local/v8_ci_gitlab-ci:8.5.1.1621_2026.2.2_1cd`, immutable ID `sha256:9141b15d1d5bb72ef0d7b62b77297819fafd62e4be34f641efbda960751161d2`.
- Executed the rebuilt release CLI using the GUI environment snapshot loader and saved host policy; no project configuration edits.
- Completed 09:50:54–09:53:56 Moscow time, exit 0 / success, duration 3:02.
- YAxUnit 99/99; Vanessa group 1 2/2, group 2 2/2; Sonar submitted; cleanup succeeded.
- Syntax stage succeeded with all 15 checks skipped, so this run does not prove syntax checks executed.
- No containers or prepare volume with this new run's ownership label remain. Original failed-run resources were preserved for diagnosis.
- Raw original preparation-control failure did not recur; its exact original cause remains unproven.

## Automated and rendered verification

- Rust lib: 128 passed, 3 ignored. Docker prepare: 8 plus new duration-freeze test passed. Graph integration: 17 passed.
- Combined final targeted GUI run: 103 passed, including metadata, failure observation, image parity, server navigation and layout.
- Image list interaction tests: independent scroll, compact back click, search after scrolling, stable action placement, 1024/1366/2560 widths.
- WPF component renders generated and inspected in `build/image-navigation-review/`; no Computer Use or UI Automation helper invoked.
- Logs: `build/run-failure-live/ci.log`, `build/run-failure-live/observe.log`, `build/history-navigation-verification-final.log`.
- Final release packaging verification recorded after completion below.

## Final release
- Standard build-release.ps1 completed successfully after the final UI/reader changes: build/history-navigation-release-final.log.
- Four binary SHA-256 files verified; archived GUI matches standalone GUI; packaging tests 4/4 passed.
- Commits: 3d7dcfc (history/finalization), 3e9fde9 (image navigation). No push.

