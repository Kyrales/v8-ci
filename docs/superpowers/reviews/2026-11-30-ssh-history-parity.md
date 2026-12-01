# SSH history parity verification

Commit: 86161ef. Independent review: /root/ssh_history_review.

Findings fixed:
- Provider history lost bounded scrolling after removing the shell ScrollViewer: ProviderPanel now uses a Grid with Pipelines in a star row.
- Optional run state failures could abort all listing: optional state directory checks and reads are guarded; submission remains without Summary.
- History read errors remain visible, successful refresh clears the error presentation.

Evidence:
- build/ssh-history-tests.log: 50 passed, 0 failed. Includes list scrolling, search/status filtering, result navigation identity, pinned image metadata, connection indicators.
- build/ssh-history-python-test.py: actual embedded listing code retained 3 submissions for valid, malformed and oversized state; only valid state enriched.
- build/ssh-history-live.log: read-only real SSH listing on 192.168.1.43, six runs with status/duration/image/result paths; no remote files changed.
- Final independent static review: no blockers; both findings closed.

Scope: direct SSH history shown in the user screenshot. CI provider history preserves its existing table and scrolling. Unknown older image names are shown as recorded image IDs. No history deletion actions added.

Release: build/ssh-history-release.log completed, four binary SHA256 hashes verified; packaging 4/4 (build/ssh-history-packaging.log).
