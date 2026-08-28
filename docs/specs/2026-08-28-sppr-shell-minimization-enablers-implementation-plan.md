# SPPR CI shell minimization enablers

## Goal

Make `v8-ci` the owner of CI execution, Allure publication, and Telegram
notification so the SPPR GitFlic repository can remove its duplicate shell
orchestration. The external GitFlic release publisher remains unchanged until
its real API contract is validated.

## Required v8-ci contract

- `notify.send` accepts the persisted emailable Allure artifact and a bounded
  diagnostics archive.
- With both files available it calls Telegram `sendMediaGroup` using real
  multipart fields (`chat_id`, `media`, `html`, `zip`). With one file it calls
  `sendDocument`; with no file it calls `sendMessage`.
- Attachments are regular, non-symlink files and each is bounded by the
  configured Telegram document limit. Secrets are redacted from the summary.
- Telegram response JSON is checked for `ok: true`; HTTP errors, malformed
  responses, cancellation, and deadline remain typed outcomes and never panic.
- The notification request records the report HTML path separately from the
  diagnostics path. Composition resolves the registered
  `results/publications/report.publish/report.html` artifact when present.
- Dry-run performs no HTTP request and persists intended-action evidence.

## TDD slices

1. [x] RED: integration test proving a live notification with HTML and diagnostics
   emits one `sendMediaGroup` multipart request and returns `Sent`.
2. [x] GREEN: implement typed request fields, attachment selection, and Telegram
   multipart calls; retain existing cancellation/deadline and bounds checks.
3. [x] RED/GREEN: cover single attachment fallbacks and make transport failure
   visible as `notification.failed`; then run
   the full integration suite.
4. [x] Mark test-failed summaries with `⚠️`, while successful and infrastructure
   outcomes remain `✅` and `❌` respectively.
5. [x] Update v8-ci configuration documentation. Do
   not change SPPR until the contract is live-validated.
6. [x] Replace the temporary `run.json` diagnostics attachment produced by
   composition with a real bounded diagnostics ZIP. This is required before
   SPPR deletes its archive-producing shell.
7. [x] Resolve publication integrations only for the selected pipeline so a
   pipeline without `notify.send` does not read Telegram secrets or construct a
   Telegram client.
8. [x] Map Telegram reject, deadline, oversized input, and client construction
   failures to infrastructure outcomes; preserve cancellation and API limits.

## Acceptance

- [x] `cargo fmt --check`, `cargo clippy --all-targets --all-features -- -D warnings`,
  and `cargo test --all-targets` pass on the supported Rust toolchain.
- [x] A local HTTP fixture observes the exact Telegram multipart field names and
  no token in request diagnostics.
- [x] SPPR can pass the report artifact and diagnostics archive without invoking
  `notify-allure-result.sh`.
- [ ] The corrected portable integration contract remains versioned as `v0.1.5`;
  the existing release assets must be rebuilt and verified before SPPR uses them.
