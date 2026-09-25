# Stage logs and transport-independent diagnostics

## Context

`v8-ci` currently sends a `diagnostics.zip` that contains only `run.json`.
The managed run state contains some useful output below `steps/`, but it is
mixed with databases, source trees, EDT workspaces, scratch data, and test
results. Some subprocess output is not persisted at all, and the common
process capture truncates each stdout and stderr stream at 1 MiB.

The diagnostics needed by a human operator are not a copy of the run store.
They are one readable chronological log per pipeline step. Those logs must be
created by the execution core and stored in managed state independently of
Telegram or any future transport.

## Goals

- Create one readable log in the managed run root for every step in the
  actual execution plan.
- Append to the log while the step is running so a partial trace survives a
  failure, timeout, cancellation, or process crash.
- Record all commands launched by `v8-ci`, their stdout and stderr, important
  internal operations, retries, outcomes, and useful timing information.
- Preserve complete output without the current 1 MiB-per-stream truncation.
- Keep logging overhead low through buffered asynchronous writes.
- Redact secrets before bytes reach durable logs.
- Let Telegram and future transports consume registered stage logs without
  knowing the list of built-in steps.
- Send only readable stage logs in Telegram diagnostics archives.

## Non-goals

- Archiving databases, dumps, source trees, EDT workspaces, hash stores,
  Allure results, scratch data, or staging data.
- Replacing `run.json` as the machine-readable lifecycle journal.
- Capturing unrelated background or operating-system processes in a
  container. The scope is the process tree and operations launched by
  `v8-ci`.
- Adding CPU, memory, or system profiling.
- Including the final `notify.send` and `v8.cleanup` logs in the archive sent
  by the same `notify.send` execution.

## Managed-state contract

Each planned step has one registered stage log directly in the managed run
root, including steps that are later skipped or cancelled before their
executor starts. Examples are:

```text
v8_prepare.log
v8_test_yaxunit.log
v8_test_va.log
report_publish.log
v8_make_cf.log
release_publish.log
notify_send.log
v8_cleanup.log
exec_4.log
```

After the execution plan is persisted, the scheduler registers and creates
the root log for every plan node before it can execute any node. RunStore owns
a registry that maps the exact step ID to its safe relative log path and plan
position. Registration rejects an ID or position that is absent from or does
not match the persisted plan. A step skipped because of dependencies, or
cancelled while still pending, receives a short explanation and timing record
and its log is completed without invoking the step executor.
Transports select logs through this registry; they never discover them with a
root-level `*.log` glob.

Each registry entry has an explicit `opening`, `active`, or `completed`
lifecycle. Starting a log first persists an `opening` intent, then securely
creates or opens the pinned regular file, then persists `active`. Completing a
log first drains and flushes its writer and only then persists `completed`.
Before final log output, RunStore persists the intended terminal `StepState`
in the registry entry. The scheduler then writes the terminal event, drains
and completes the log, and finally applies that exact pending state to the
step and clears it from the registry. Telegram may select a log only when
both the step state and log lifecycle are terminal.

Recovery reconciles every nonterminal registry entry before executing more
work. An `opening` entry may create a missing file or accept only the exact
safe regular file named by the intent. An `active` entry is reopened in append
mode and receives a recovery/continuation boundary. A terminal step paired
with an active log is flushed, closed, and completed during reconciliation.
A completed log paired with a `Running` step is never executed again:
reconciliation idempotently applies its persisted pending terminal state. If
that pending state is missing or contradictory, recovery changes the step to
an explicit infrastructure failure and records the recovery decision rather
than guessing the original outcome. An unsafe, foreign, linked, or
contradictory file fails closed. A file with no registry entry is an orphan
and is never selected by a transport.

The filename is derived deterministically from the step ID by replacing
separators such as dots with underscores. RunStore detects filename
collisions and assigns a stable suffix so one step can never overwrite
another. A retry or resumed execution of the same logical step appends to the
registered file and adds explicit attempt or continuation boundaries.

This mechanism is plan-driven. A future built-in step or an `exec.N` step
automatically receives a log and becomes available to transports without a
Telegram-specific code change.

Stage logs remain after `v8.cleanup`. Existing whole-run retention remains
responsible for eventually removing them with the rest of an expired run.

## Log ownership and data flow

The scheduler establishes the active stage-log context before calling a step
executor. After the executor returns, it writes the terminal outcome into the
log, drains and completes the log, and only then persists the terminal step
state. All execution paths use that context:

```text
scheduler
  -> stage log writer
     <- v8-ci lifecycle and operation events
     <- subprocess stdout
     <- subprocess stderr
     <- selected text logs produced only as files by external tools
```

The context is an explicit cloneable `StageLogHandle` passed to the step and
to every subprocess or integration operation it starts. It is not global or
thread-local mutable state. Concurrent ready steps therefore cannot mix their
events, and helper commands can be attributed to their owning step.

One writer task owns each active log file. Producers submit structured log
events through a bounded channel. The writer formats events, preserves their
observed order, and writes through a buffered file. It flushes at least once
per second and at command, attempt, and step boundaries. It does not call
`fsync` for every line.

Backpressure is allowed when the writer cannot keep up; output is never
silently dropped. A normal error, timeout, or cancellation closes and flushes
the writer. A hard container or host failure may lose at most the most recent
buffer interval.

Failure to create, append, or flush the required stage log is an
infrastructure failure. Continuing silently without the required diagnostic
record is not permitted.

## Subprocess capture

Subprocess stdout and stderr are read concurrently and streamed to the active
stage writer. The log records the order in which chunks are observed;
cross-pipe ordering more precise than the operating system exposes is not
claimed.

The stream sink is connected where `SystemProcessPort` drains the two OS
pipes, before the bounded in-memory tails are formed. Timeout and cancellation
still drain both pipes through shutdown, emit their lifecycle events, and
flush the sink before `ProcessPort::run` returns an error. This guarantees that
an error return does not discard output already received from the child.

The existing 1 MiB in-memory capture must no longer define the durable log.
Small bounded tails may remain in memory where existing error classification
needs them, but the full redacted streams go to the stage log.

Each process log context carries the union of the run-level redactions and
the secrets supplied by that concrete command, including executor-added
environment values and `ProcessSensitivity`. `SystemProcessPort` owns an
independent streaming redactor for each `(process, stdout)` and `(process,
stderr)` stream before it submits bytes to the shared stage writer. This keeps
chunk-boundary state correct when concurrent streams contain different
secrets. The writer still redacts internal structured events and imported
files with the run/operation redaction set.

Every child process produces concise structural events:

- command start, with a redacted command line and configured timeout;
- raw stdout and stderr blocks, labelled by stream and process;
- command completion with status, exit code when available, and duration;
- timeout, cancellation request, forced termination, and final stop when
  applicable.

The process scope includes commands invoked through `RunnerClient`, direct
RAC and Designer calls, migration, `prepare.after`, configured `exec` steps,
CF creation, publication HTTP operations, cleanup operations, and relevant
Docker executor commands initiated for the step.

## External file logs

Some tools write important diagnostics only to files, for example
`runner.log`, `enterprise.out.log`, platform output, EDT logs, and MCP action
logs. Known text logs are appended to the active stage log at the owning
operation boundary:

```text
--- file: runner.log begin ---
...
--- file: runner.log end ---
```

Collection uses an explicit allowlist of known log locations or files
reported by the invoked tool. It does not recursively collect arbitrary
files from `steps`, `scratch`, `staging`, an infobase, or an EDT workspace.

Each owning operation defines its allowed sources. Import runs in a finally-
style path after success, nonzero exit, timeout, or cancellation and also
during run recovery when an operation left allowed files behind. RunStore
tracks an import identity made from the step, attempt, operation, and safe
source path together with its imported byte offset. Before append it persists
a pending checkpoint in `run.json` containing the current stage-log position
and the fixed source snapshot end. The writer emits only readable
`[ЛОГ-ФАЙЛ] Начало` and `[ЛОГ-ФАЙЛ] Конец` markers around redacted content,
flushes the complete range, and then commits the imported offset while clearing
the checkpoint. During recovery an unfinished append is truncated to the saved
stage-log position before the same range is retried. Thus a crash between append
and `run.json` replacement neither duplicates nor loses a completed range, while
technical identities, byte ranges, and hashes stay out of the operator log.
Fault-injection covers every boundary of this protocol. Legacy technical markers
remain readable only to recover runs started by an older binary.

Missing optional external logs produce a warning in the stage log but do not
change an otherwise successful step outcome. Non-regular, linked, binary,
unsafe, or unreadable files are not copied; the reason is logged. The same
file is not imported twice within an attempt.

## Human-readable format and timing

Structural messages use Russian labels and timestamps in the configured
`Europe/Moscow` timezone. The timestamp includes milliseconds and the UTC
offset. Durations use a monotonic clock so wall-clock adjustments cannot
corrupt them.

```text
2026-09-24T12:10:15.120+03:00 [ЭТАП] Начало: v8.test.va
2026-09-24T12:10:15.128+03:00 [ПОПЫТКА] Начало: 1 из максимум 2

2026-09-24T12:10:15.141+03:00 [ПРОЦЕСС] Начало: v8-runner; таймаут=20 мин
2026-09-24T12:10:15.141+03:00 [КОМАНДА] v8-runner --config ... test va

--- STDOUT: v8-runner ---
...
--- STDERR: v8-runner ---
...

2026-09-24T12:14:31.797+03:00 [ПРОЦЕСС] Конец: v8-runner; результат=код выхода 1; длительность=4 мин 16,656 с
```

Raw stdout and stderr lines are not prefixed individually with timestamps.
Timestamps belong to structural events so the log remains readable.

The log records only timing useful to an operator:

- step start, completion, outcome, and total duration;
- attempt start, completion, outcome, retry reason, and duration;
- child-process start, completion, status, exit code, timeout, and duration;
- material waits for locks or resources;
- retry delay;
- timeout, cancellation, and forced-termination transitions;
- high-level operation durations such as restoring or copying an infobase
  and publishing through an external service.

Fine-grained timestamps such as first output byte, last output byte, every
raw line, or every imported file are deliberately omitted.

## Redaction

All data is redacted before it reaches the durable log. This includes command
arguments, stdout, stderr, imported external logs, internal messages, URLs,
and remote error bodies.

Redaction is streaming and retains enough suffix and UTF-8 decoder state to
detect a known secret split across adjacent byte chunks. Passwords, tokens,
permission codes, and other secrets registered in `RedactionSet` become
`[REDACTED]`. Structured URL userinfo and values of known sensitive fields
such as `password`, `token`, `secret`, and `key` are masked when their format
is recognized. Environment values are never dumped. If environment context
is useful, only safe variable names may be recorded.

The contract does not claim to discover an arbitrary unknown credential
printed as unstructured child output. Callers must register every credential
they supply, and tests cover chunk boundaries, split UTF-8, URL credentials,
and sensitive key/value fields.

The stage-log registry accepts only safe relative root filenames. Log files
must be regular non-link files belonging to the pinned managed run root.

## Transport-independent collection

RunStore exposes completed registered stage logs in execution-plan order. A
transport asks for this collection and does not encode current built-in step
names.

Root stage logs are authoritative local managed state and are deliberately not
added to the continuation handoff. Continuation is pinned to the same physical
runner and reopens the same RunStore; duplicating logs into the bounded handoff
would introduce conflicting copies and unnecessary size failures.

At `notify.send`, all writers for earlier completed steps are flushed. The
Telegram diagnostics snapshot contains only those completed registered logs.
It excludes `notify_send.log`, which is still active, and `v8_cleanup.log`,
which has not run. Both files are nevertheless created and completed in
managed state.

`run.json` remains in managed state but is not included in the user-facing
diagnostics archive.

## Telegram packaging

The common case is one flat archive:

```text
diagnostics.zip
  v8_prepare.log
  v8_test_yaxunit.log
  v8_test_va.log
  report_publish.log
  v8_make_cf.log
  release_publish.log
  future_check.log
```

Entries follow execution-plan order. Only the registered basename is used;
no managed-state directory tree appears in the archive.

The existing internal 8 MiB archive limit is removed. An archive up to 45
MiB is sent as one Telegram document. Above that threshold, logs are packed
into multiple independently readable archives named
`diagnostics.part-01.zip`, `diagnostics.part-02.zip`, and so on. Whole logs
are kept together when possible. If one compressed log alone exceeds the
threshold, only its transport copy is split into numbered text parts; the
managed-state log remains one file.

`NotificationDeliveryPlan` carries ordered single-batch requests and an
attachment-manifest hash. The notifier streams pinned regular files into each
multipart request instead of reading every attachment into a `Vec<u8>`. A
request contains no more than Telegram's media-group attachment bound; the
first batch carries the report HTML and caption when available, and later
batches carry remaining archives. All batches share the configured
notification deadline.

Before the first request, the layer that owns mutable `RunStore` builds the
archives and Telegram batches, persists their ordered attachment manifest,
and only then starts network delivery. Telegram transport is a stateless
single-batch sender; the composition/publish orchestration calls it once per
batch so durable state never has to be mutated through `Notifier::notify`.
The orchestrator persists the batch index as in flight before each call and,
after an acknowledgement, persists the new acknowledged count before calling
the transport again. A definite rejection may clear the in-flight marker and
be retried according to the existing notification policy. A timeout, process
crash, or transport loss after dispatch is ambiguous: the intent is retained
and automatic resend of that batch stops so an already accepted batch is not
silently duplicated. Continuation may resume with the next unsent batch only
when no ambiguous in-flight marker exists. Dry-run evidence records every
planned attachment and size.

Every candidate archive is built in a temporary file and measured after ZIP
finalization. If it exceeds 45 MiB, it is discarded and rebuilt without the
last entry; the entry is then tried in a fresh archive. Published archives are
atomically renamed only after their final size is known, so an already-written
`ZipWriter` is never rolled back and entries cannot be duplicated. A single
oversized compressed log uses the transport-only text-part split described
above and each resulting archive is measured by the same rule.

Packaging must never truncate logs. An archive or Telegram failure is
reported through the existing typed notification outcome and does not alter
the durable stage logs.

## Error behavior

- Required stage-log creation, append, or final flush failure produces an
  infrastructure failure.
- Missing optional external tool logs produce warnings in the stage log.
- Unsafe external files are rejected and described without following links
  or reading outside the run root.
- Invalid text is represented safely with a clear replacement or diagnostic
  marker; it cannot break archive creation.
- Log packaging reads pinned regular files and verifies that they still match
  the registered run-root paths.
- No log or archive failure may expose unredacted secret material in another
  error message.

## Verification strategy

Unit coverage must prove:

- deterministic safe filenames, collision handling, and plan ordering;
- crash recovery for `opening`, `active`, completed, orphaned, missing, and
  unsafe stage-log files;
- buffered append and explicit flush behavior;
- streaming redaction across arbitrary byte and UTF-8 chunk boundaries;
- readable formatting of stage, attempt, process, retry, timeout, and cancel
  events in `Europe/Moscow`;
- complete mixed stdout and stderr capture beyond 1 MiB;
- allowlisted external-log import and duplicate prevention;
- rejection of links, non-regular files, traversal, binary input, and files
  outside the managed run root;
- archive selection uses the registry rather than a filesystem glob;
- `run.json`, databases, workspaces, results, scratch, and staging never
  enter the archive;
- independent archive splitting and the single-oversized-log fallback.
- ordered multi-batch notification checkpointing, definite rejection, and
  ambiguous delivery without automatic duplication.

Integration coverage must prove:

- prepare, YAxUnit, VA, publication, custom exec, and cleanup each create a
  root stage log;
- retry and continuation append to the same logical log with clear
  boundaries;
- timeout and cancellation preserve all output received before termination;
- allowed external files are imported on success, failure, timeout,
  cancellation, and recovery without duplicate completed sections;
- an injected writer failure maps to an infrastructure outcome;
- Telegram receives only completed pre-notification stage logs;
- future or synthetic step IDs are included without Telegram code changes;
- a high-volume output fixture shows no truncation and no material runtime
  regression from logging.

## Acceptance criteria

An operator can open one root log for a step and follow that step from start
to finish without consulting internal JSON files or traversing working
directories. The same registered logs are available to Telegram and future
transports. Diagnostics contain no databases, source trees, test-result
collections, scratch data, secrets, or unexplained truncation.
