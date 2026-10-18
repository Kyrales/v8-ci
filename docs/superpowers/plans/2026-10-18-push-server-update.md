# Push and server update implementation plan

> **For agentic workers:** Use superpowers:executing-plans or subagent-driven-development task by task.

**Goal:** One GUI push action publishes and updates configured CI host.
**Architecture:** Optional project postPush hook; existing Docker publish followed by owned recoverable DockerUpdate process using CliClient/OperationRegistry.
**Tech Stack:** WPF C#, PowerShell7, existing Docker helper.
**Spec:** ../specs/2026-10-18-push-server-update-design.md

## Constraints
No project addresses in universal GUI. No shell command string interpolation for arguments. No secrets in settings/logs. No new dependencies. Standard build-release.ps1.

## Review focus
Partial success and cancellation; trusted script changes after push; correct operation ownership; no duplicate clicks; clean host cache after update.

- [x] Add backend DockerUpdate operation and lifecycle tests; RED/GREEN.
- [x] Add project settings/UI, trust and PushAsync chain, tests; RED/GREEN.
- [x] Configure v8_ci_gitlab ignored GUI settings; commit helper/docs and verify full real PushAsync update.
- [ ] Sol high review, corrections, docs/changelog, standard release and checksums; mark completed and commit.
