# Profile policy fix

Approved scope: derive host permissions from the selected run profile; inherit whole executor/infobase sections as the CLI does; invalidate policy readiness when the selection changes. Keep version 0.1.20 and existing working-tree changes.

- [x] Reproduce unused Linux profile failure and profile-switch trust in GUI tests.
- [x] Pass the run profile to policy generation and check only effective sections.
- [x] Run GUI tests, review the diff, run `./build-release.ps1`, verify all binaries and checksums.

Verification: 37 focused regression tests pass; 5 published Packaging tests pass. Standard Release suite: 749 pass, 6 failures; five readiness fixtures needed selecting the profile before approving its policy and pass in the focused rerun. Remaining FieldCoverageTests.EverySupportedFieldHasEditorAndValidation failure names pre-existing release.publish.gitlab.insecure_skip_tls_verify missing from the GUI field catalog. Unfiltered run also encounters unconfigured Workstation/Packaging prerequisites; configured Packaging rerun passes. Reports: build/test-results/profile-policy. Release script exited 0; all four binary SHA-256 files match, Windows CLI reports 0.1.20, ZIP exists. Read-only independent review found no blocking issues.
