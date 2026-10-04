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
