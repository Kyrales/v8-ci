# Project image filter and compatibility check review

## Implemented

- Current PC and SSH share a default project-only checkbox, remembered during the window session. Unchecking shows all CI images. Search filters cached rows only; the service-image expander is preserved. Active/saved project references remain visible.
- New local and SSH recipes contain a `v8-ci.project` label. A stable hash of normalized Unicode project name is portable across hosts; legacy image association falls back to saved references/repository and exact project repository basename.
- Selecting an image runs a bounded check on immutable ID, not its mutable tag. Linux amd64 metadata, runnable v8-runner, executable 1C and required EDT are checked. EDT requirements reuse the effective runner source resolver, including local overrides and tool extensions.
- The temporary container has no network, host mounts or project credentials; its root is read-only with a disposable /tmp. It is removed normally and explicit cleanup is attempted on timeout/cancellation/failure.
- Local selection is saved only after success and existing identity/context rechecks. GitLab activation checks before PendingImageChange/write, then revalidates tag and registry digest. Transport failures do not claim incompatibility. Profile seed/licensing/database compatibility stays at launch.
- Safe optional-label metadata access also fixes inspection of ordinary images without Docker labels.

## Independent review

`image_filter_review` found a Unicode project-name collision in an initial slug-based label. Replaced the label with a Unicode-preserving stable identity; added Cyrillic and slug-collision regressions. Reviewer confirmed the finding closed, no further blockers.

## Evidence

- Final targeted suite: 126 passed (`build/project-images-final-checks.log`), including component metadata, project labels, source requirements, image filter/search/service group, remote error handling and history copy buttons.
- An intermediate run overlapped release-directory cleanup and lacked the embedded musl test resource (2 failures). Reran the suite with the explicit stable target musl artifact: 126/126 passed. A fake-Docker matcher was also updated to recognize the corrected optional-label format.
- Real local Docker: existing `local/v8_ci_gitlab-ci:8.5.1.1621_2026.2.2_1cd` passes; ordinary `postgres:17` is rejected specifically for missing v8-runner; no check containers remain (`build/project-images-live-verified.log`, `build/project-images-live-final.log`). No working image selection changed in these probes.
- Real SSH `192.168.1.59`: current working image passes and no check containers remain (`build/project-images-live-verified.log`). `192.168.1.43` did not respond within connection timeout; the successful real SSH check used .59.
- Existing real catalog and isolated selection tests: 2 passed (`build/project-images-catalog-live.log`).
- Final packaging verification is appended after release completion.

## Final release
- Standard build-release.ps1 succeeded (build/project-images-release-final.log). Four binaries and their SHA-256 files verified; packaging 4/4 passed.
- Latest small image-list change and history button layout rerun: 30/30 passed; project-only scroll layout checked at 1024/1366/2560.
- No push.

