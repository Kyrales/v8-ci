# Task 6 report: local/Docker executor contexts and RunnerIdentity

## Result

Implemented local and Docker executor contexts over the existing `ProcessPort`.
The public executor surface now provides generic kind dispatch, host/container path
mapping, direct-argv execution, cached runner probing, minimal version envelopes and
identities, image-path runtime probing, policy-filtered environment, typed failures,
and ownership-verified Docker cleanup.

Docker preparation inspects the configured image exactly once and stores its immutable
image ID. Every subsequent container uses that ID, a unique safe name, and run/step
labels. Project/run roots are mounted `ro`/`rw`; requested mounts are canonicalized,
checked against host policy, and rejected when targets are relative, parent-traversing,
or overlap reserved/custom targets. Host and image locators remain distinct.

## TDD evidence

Initial RED:

```text
cargo test --test executor
error[E0432]: unresolved import `v8_ci::executor`
could not find `executor` in `v8_ci`
exit 1
```

Subsequent focused RED/GREEN slices found and fixed:

- mapping not-yet-created output paths while retaining canonical ancestor identity;
- cancellation cleanup for the ephemeral runner-probe container;
- missing executor-env values in process redaction sets;
- relative container mount targets;
- Windows Docker argv receiving canonical `\\?\C:\...` mount paths (live Docker
  returned exit 125); argv presentation now strips only the verbatim prefix.

Final focused GREEN:

```text
cargo test --test executor
running 9 tests
test result: ok. 9 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out
```

## Gate evidence

```text
cargo fmt -- --check
exit 0

cargo clippy --all-targets --all-features -- -D warnings
Finished `dev` profile ...; exit 0

cargo test --all-targets --all-features
executor 9/9; config 21/21; planner 10/10; run_store 31/31;
process scenarios 11/11; all remaining targets passed; exit 0

git diff --check
exit 0
```

The feature-gated real Docker contour also passed locally with:

```text
V8_CI_DOCKER_TEST_IMAGE=registry.gitflic.ru/project/rt-vt/onec-images/sppr-ci@sha256:8c70...787b
cargo test --features docker-integration --test docker_integration -- --test-threads=1 --nocapture
test result: ok. 1 passed; 0 failed
```

It verified the pinned image identity, read-only project mount, writable run mount,
allowlisted/redacted environment, timeout cleanup, and zero remaining run-labelled
containers. Without a configured local pinned image the contour reports itself
unavailable explicitly and does not claim external acceptance.

## Files

- `src/executor/mod.rs`: shared context, commands, identity/envelope, typed errors,
  generic dispatch, and `RuntimeProbe` implementation.
- `src/executor/local.rs`: direct local argv execution and canonical host mapping.
- `src/executor/docker.rs`: image pinning, mounts/path mapping, CLI construction,
  probes, and ownership-verified stop/kill/absence cleanup.
- `tests/executor.rs`: deterministic fake-port contract coverage.
- `tests/docker_integration.rs`: opt-in real Docker lifecycle contour.
- `src/lib.rs`: executor module export.

## Concerns and boundaries

Strict per-command runner compatibility remains Task 7. Server Ref discovery needs the
typed RAC/server-provider adapter owned by Task 11; until that adapter is supplied, the
executor-backed `RuntimeProbe` returns an explicit `ConfigError::RuntimeProbe` for that
method rather than inventing RAC argv or reporting success. No plan checkboxes changed.
