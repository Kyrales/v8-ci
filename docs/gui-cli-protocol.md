# GUI CLI protocol

GUI and CLI share the Cargo package version. A client checks `--version` and
command `--help` before using the opt-in flags. Normal console behavior remains
unchanged. Machine commands use UTF-8.

`--gui-events` reserves stdout for protocol 1 JSON Lines. Human progress and
diagnostics go to stderr. Every event is flushed immediately. Additional fields
may be ignored; a different protocol must be rejected.

```json
{"protocol":1,"event":"run-started","run_id":"9f7c63e6-1838-42f7-8db5-cd52b040301a","run_root":"C:/runs/example"}
{"protocol":1,"event":"invocation-finished","exit_code":0,"run_id":"9f7c63e6-1838-42f7-8db5-cd52b040301a"}
```

The root is absolute. Before a store exists there is no run ID: the finished
event omits it. Invocation completion is **not** staged run completion; read
the CLI-owned `run.json` for lifecycle and stages. Exit codes: 0 success, 1 test
failure, 2 configuration, 3 infrastructure, 130 cancellation.

`--gui-control` reads redirected stdin JSON Lines for cancellable validate,
run, continue and cleanup invocations:

```json
{"protocol":1,"command":"cancel"}
```

Cancellation is idempotent and addressed to this process. EOF does not cancel.
Invalid/unsupported messages produce a safe stderr diagnostic without quoting
their content. Plan and clean are synchronous commands without GUI cancellation.
Clients must continuously drain both output streams while waiting for cleanup.

The flags and DTOs are introduced before runtime wiring. Shipping compatibility
requires the complete CLI contract test gate; flag presence alone during
development does not prove functioning cancellation.

## Docker execution identity

`validate`, `run` and `continue` accept `--docker-context NAME`,
`--expected-docker-endpoint HOST` and `--expected-docker-image-id ID`.
`cleanup` accepts context and endpoint; its image ID comes from the saved run.
These options require a Docker executor. An endpoint or image mismatch exits 3
before runner probes or container creation. The endpoint is the exact
`Endpoints.docker.Host` string reported by Docker context inspect.

Explicit Docker execution resolves context, endpoint and immutable image ID.
Container operations pass the selected context explicitly. A private temporary
client configuration captures that context and its Docker TLS material before
the probe, so later edits to the user's context cannot redirect run, ownership
inspection, stop or kill. The snapshot excludes registry credentials and other
contexts, is protected for the current user, and is removed when the executor
is dropped. Original context endpoint checks still refuse a retargeted context
before starting another command or cancellation cleanup. The user's global
current context is never changed.

New staged Docker snapshots and handoffs retain the original image ID.
Continuation uses that ID directly, even if the configured tag was retagged;
a receiving host can select its own context/endpoint with the same image ID.
A conflicting expected ID is rejected before claiming a handoff generation.
Cleanup uses the saved receiving context/endpoint and image ID. Legacy records
without Docker identity require an explicit context and endpoint mapping;
continuation requires an original immutable image ID.

Container environment values travel in the child process environment, with
only `--env NAME` in argv. Docker control variables (`DOCKER_*`) are rejected.
The Docker client config path is explicit and comes from the trusted parent
configuration, so container HOME/USERPROFILE do not redirect its context store.
Inspect and cleanup requests do not receive container secrets.

Manual cleanup of an unfinished run returns its established terminal status
130 (cancelled). Resource release is recorded in `run.json`; this status is
separate from a cancellation of the cleanup process itself.

## Readonly staged validation

`validate --staged --through STEP` accepts `--profile`, `--pipeline`,
`--context FILE` or `--ci-context JSON`, `--handoff-in DIRECTORY`,
`--handoff-out DIRECTORY` and the Docker expectations above. Exactly one CI
context source is required. The continuation policy and its configured roots
must already exist; validation does not create them.

Without handoff input, an output directory selects initial segment validation.
Without input or output, `--through v8.cleanup` selects the exact indexed
cleanup candidate for that CI context. Other segments require an output.
With input, validation checks the authoritative indexed plan, snapshot,
outcomes, artifacts, generation and available run lease. Active or stale runs
are refused. Pending export recovery accepts an already written handoff only
when its generation, nonce and frontier match the durable pending export.

Validation does not allocate a run UUID/store, write configuration/effective
runner files, claim a generation, reserve resources, export handoffs or create
containers/databases. Initial/continuation executor checks use only local
version probes or Docker context/image inspection. Indexed Docker cleanup
checks its saved endpoint without requiring the image. Pending export recovery
does not require a runner or Docker executable because it executes no stages.
In GUI mode validation emits only `invocation-finished`, without a run ID.

## Clean preview and outcome

`clean --json --older-than 24h [--root-id ID] [--dry-run]` writes a single
protocol 1 JSON object to stdout; progress stays on stderr. It conflicts with
`--gui-events` and `--gui-control`, including flags before the subcommand.
Resource cleanup remains the separate `cleanup` command.

The report contains `command: "clean"`, `dry_run`, `older_than_seconds`,
`complete`, `roots`, `actions`, `counters` and `diagnostics`.
Roots have `root_id`, absolute `path`, and `kind` (`local` or `managed`).
Actions have `run_id`, `root_id`, absolute `path`, `outcome` (`would-remove`
or `removed`) and nullable `size_bytes`. Counters contain `examined`, `deleted`,
`skipped`, `failed`, nullable `candidate_size_bytes` and `deleted_size_bytes`.
Sizes are logical file bytes, not physical disk allocation. Aggregate sizes
are null if errors prevent a complete scan; unknown values are not zero.

`complete` is false and exit code is 3 on partial scan/candidate errors.
Diagnostics identify the absolute path and failed operation without file
contents or credentials. Active/recent/retained/foreign entries are skipped
and do not alone make a scan incomplete. Failures before a report can be
produced return nonzero with stderr. Invalid policy or root selection is not
reported as an empty successful scan.

Preview does not create leases or remove empty directories. It checks existing
lease availability and current candidate eligibility; its actions are a point
in time preview. Actual deletion performs a fresh scan, acquires each run lease
and rechecks its eligibility and confinement. It never consumes a cached preview
as deletion authorization. Example fixture: `tests/fixtures/gui/clean-preview.json`.
