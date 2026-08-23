# Task 2 report: typed config, interpolation, and host policy

## Result

Implemented the complete immutable raw/resolved configuration model, YAML loading,
policy-gated full-form environment interpolation, secret redaction, host/image seed
locators, typed file/server infobases, short/extended pipeline steps, integration
publication modes, static validation, and the executor-independent cancellable
`RuntimeProbe` port.

## TDD evidence

RED command:

```text
cargo test --test config
error[E0432]: unresolved import `v8_ci::config`
error[E0433]: failed to resolve: could not find `config` in `v8_ci`
test result: compilation failed (exit 1)
```

The failure was caused by the intentionally absent production module, after the
behavior tests and fixtures had been written.

Final GREEN command:

```text
cargo test --test config
running 11 tests
test result: ok. 11 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out
```

An additional TDD slice covered image-scoped EPF rejection with a local executor:
the focused test first failed at the new assertion, then passed after the resolver
and static validator were updated.

## Verification

```text
cargo fmt --check
exit 0

cargo clippy --all-targets -- -D warnings
Finished `dev` profile ... (exit 0)

cargo test --all-targets
CLI: 2 passed; config: 11 passed; total failures: 0 (exit 0)
```

## Files

- `src/config/mod.rs`: public configuration surface.
- `src/config/model.rs`: raw/resolved DTOs, secrets, policy, errors, and runtime port.
- `src/config/load.rs`: side-effect-free YAML loading that retains, but does not read,
  the supplied environment source.
- `src/config/validate.rs`: interpolation, resolution, policy checks, static graph
  validation, and cancellable runtime probes.
- `tests/config.rs` and `tests/fixtures/config/*`: file/server/image/integration,
  round-trip, redaction, named error, no-side-effect, runtime contract, and
  cancellation coverage.
- `Cargo.toml`/`Cargo.lock` and `src/lib.rs`: required dependencies and module export.

## Requirement coverage

- Short and extended built-in steps, typed `exec`, timeout parsing, and test-only retry.
- Raw YAML round-trip across executor, infobase, prepare, pipeline, lock, and all three
  integration DTO groups; omitted publication mode resolves to `Disabled`.
- Full `${NAME}` interpolation only; administrative allowlist is checked before an
  environment read. Executor/exec environment requests are intersected with policy.
- Secret fields and allowed environment values populate `RedactionSet`; `SecretString`
  has redacted `Debug` and `Display`.
- Host seeds alone are canonicalized; image paths require absolute POSIX syntax and a
  Docker executor. File `.1CD`/`.dt`, server `.dt`, image seed, and image EPF are covered.
- Mount roots, non-overlapping Docker targets, trusted origins/pipelines, exact approved
  shared-lock roots, default pipeline existence, known steps, and graph inputs are
  validated with concrete `ConfigError` variants.
- Static validation invokes no runtime boundary. Runtime validation covers runner
  version, all three registered server Refs, image seed/EPF paths, and cancellation.

## Concerns

No open implementation concerns. Executor-backed probes and strict per-command runner
compatibility remain intentionally deferred to Tasks 6 and 7.
