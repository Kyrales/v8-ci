# Saved server input wizard verification

Confirmed on 192.168.1.43 before fix: VerifyInputs missing0, storage preflight rejects31.1GiB versus40GiB. All four files exist and persisted current settings can Describe and SetServerPaths correctly. Exact original open-window snapshot unavailable; original screenshot error was masked, so it is not claimed to have been fully reconstructed.

Reproduced stale card profile versus newer saved settings in WPF regression: wizard originally did not load saved distributions (2 failing tests in build/saved-server-input-red.log). Fixed opening to read actual stored profile with same SSH identity; changed endpoint rejects reuse of transport. Error display now preserves precise ownership/base-name errors; invalid composition cannot continue.

Independent reviewer: saved_inputs_review. No blocking runtime findings. Fixed reviewer test-fixture missing-path handling and runner-specific error guidance. No weakened path ownership or disk threshold; cp --reflink=auto is not a guaranteed zero-cost copy.

52 targeted tests passed, build/saved-server-input-final.log: stale-to-current wizard, correct server paths/tag, invalid scope, invalid base name, input preservation/cache/build safety. Saved runner now included in VerifyInputs. Live read-only recheck: build/server-input-check-fixed.log, missing0; explicit separate space failure; no transfer or build launched.

Standard release pending: build/saved-server-input-release.log. No server data deleted and no image rebuilt on server. Existing31.1GiB free still below conservative40GiB requirement.
- Final independent spot check of commit9b13e55: no runtime blockers; reviewer confirmed runner guidance, button enablement order and preserved ownership/storage guards.
- Release completed: build/saved-server-input-release.log. Four Windows/Linux binary SHA256 files match; packaging4/4 passed (build/saved-server-input-packaging.log). EXE build/release/windows/v8-ci_gui.exe. No push.
