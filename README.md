# v8-ci

`v8-ci` is a portable Rust command-line runner for short 1C CI pipelines. It validates a typed
YAML configuration, prints a deterministic plan, executes `v8-runner` as an external process,
and keeps durable run state and diagnostics under `build/v8-ci/<run-id>`.

## Install and quick start

Download the archive for your platform, verify its published SHA-256, unpack it, and run:

```text
v8-ci --help
v8-ci --config v8ci.yaml --policy host-policy.yaml validate
v8-ci --config v8ci.yaml --policy host-policy.yaml plan ci
v8-ci --config v8ci.yaml --policy host-policy.yaml run ci
```

Start from `v8ci.example.yaml`. The repository configuration requests capabilities; the separate
administrator-owned policy grants environment names, mount roots, trusted HTTPS origins, trusted
live publication, and shared lock roots. With no explicit `--policy` or `V8_CI_POLICY`, policy is
deny-all. `plan` performs only static parsing, resolution, validation, and DAG serialization; it
does not start Docker, `v8-runner`, RAC, or network requests.

## File, Docker, and server profiles

A file profile copies `.1CD`/`.dt` seed data into its unique run directory. The seed is never
modified, tests receive isolated copies, and successful completion removes database payloads.
Docker project mounts are read-only and run storage is read-write. Server profiles use three
pre-registered CI database Refs and shared/local lock policy; server restore remains an explicit
operator action.

Publication modes are `disabled`, `dry-run`, and `live`. Disabled and dry-run make no remote
request; dry-run retains intended-action evidence. Live mode requires both a trusted pipeline and
trusted credential-free HTTPS origin in host policy. Never put literal production credentials in
repository YAML.

## Exit codes and cancellation

| Code | Meaning |
| ---: | --- |
| 0 | success |
| 1 | confirmed test failure |
| 2 | command/configuration error |
| 3 | infrastructure failure |
| 130 | Ctrl-C, Ctrl-Break, or SIGTERM cancellation |

Cancellation is installed before runtime preflight and propagated to owned processes and
containers. If a run directory already exists, `run.json` is terminalized before exit.

## Diagnostics and security

Inspect `run.json`, `plan.json`, `results/`, and `steps/*/` inside the run root. Effective runner
configuration is private temporary data and is deleted. Secrets are redacted from diagnostics,
plans, logs, and run records. External commands use direct argv, an allowlisted environment, and
bounded cancellation; `v8-runner` remains an external executable, never a linked crate.

## Acceptance and release

Ordinary gates are `cargo test --all-targets --all-features`, `cargo fmt -- --check`, and
`cargo clippy --all-targets --all-features -- -D warnings`. Release CI pins `cargo-audit 0.21.2`,
builds Windows x86_64, Linux GNU, and Linux musl archives, publishes SHA-256 files, and smoke-tests
the archived binary with `v8-ci --help`.

Live file acceptance is opt-in. Set exactly
`V8_CI_ACCEPTANCE_EDT_PROJECT`, `V8_CI_ACCEPTANCE_XML_PROJECT`, `V8_CI_ACCEPTANCE_SEED`, and
`V8_CI_ACCEPTANCE_IMAGE`, then run the named `live_file_acceptance` tests with
`--nocapture --test-threads=1`. First verify Docker and the image manually as documented in the
implementation plan. Do not modify SPPR/server checkouts or switch CI entrypoints without a
separate authorization, clean-tree checks, equivalence evidence, and rollback notes.
