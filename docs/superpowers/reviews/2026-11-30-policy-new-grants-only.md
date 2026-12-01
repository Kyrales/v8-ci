# Host-policy permission review verification

- Changed GUI save-time trust decisions from full text changes to cumulative per-project permission grants. Execution still requires the exact saved policy bytes and path; repository files do not establish approval.
- Previously accepted grants survive profile changes, removal/reintroduction and GUI reload. Empty policies need no approval. New permissions are shown explicitly and cancellation preserves the old trust state.
- Existing v1 approval migrates only if the stored approved file still has its exact recorded hash. New grant history is written only after the existing successful-save and hash/input checks.
- Covered fields include environment, mounts, shared locks, Sonar endpoint/root pairs, resource registry and continuation fields. Numeric handoff limits may shrink without review; growing beyond all approved limits requires review.
- Independent reviewer found relative paths could authorize different external-policy directories. Grant extraction now resolves paths against the policy location, including legacy migration. The follow-up found a file-only canonicalizer rejected directories; existing directory grants now use ProjectCatalog.FinalPath. Added 14 regressions for relative bases and existing directories. Reviewer confirmed both findings closed.
- Initial regression reproduced the old repeated prompt (expected one review, observed two). Final targeted policy suite: 48 passed (`build/policy-grants-verified.log`). Tests include reload, migration, tampering, new-grant cancellation, exact-byte trust and failed-save behavior.
- Release is pending while the user's GUI process holds build/release/windows/v8-ci_gui.exe. The process was not stopped.
`2026-11-30`: Pending release completed together with unified image selection via standard build-release.ps1, log build/run-images-release.log. Four binary hashes match and packaging 4/4 passes.
