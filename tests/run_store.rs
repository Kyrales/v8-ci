use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::{Path, PathBuf};
#[cfg(windows)]
use std::process::Command;

use tempfile::tempdir;
use v8_ci::domain::{aggregate_exit, AppExitCode, StepState};
use v8_ci::run_store::{DatabasePayloadKind, RunLease, RunStore, RunStoreError};
use v8_ci::{
    config::{
        load_config, resolve_config, EnvError, EnvSource, ExecSpec, HostPolicy, PipelineConfig,
        SecretString, Selection, StepSpec,
    },
    planner::Planner,
};

#[test]
fn cancellation_wins_then_infra_then_tests() {
    assert_eq!(
        aggregate_exit(true, &[StepState::InfraFailed]),
        AppExitCode::Cancelled
    );
    assert_eq!(
        aggregate_exit(
            false,
            &[StepState::Cancelled {
                reason: "signal".to_owned(),
            }]
        ),
        AppExitCode::Cancelled
    );
    assert_eq!(
        aggregate_exit(false, &[StepState::InfraFailed, StepState::TestFailed]),
        AppExitCode::Infra
    );
    assert_eq!(
        aggregate_exit(false, &[StepState::TestFailed]),
        AppExitCode::Test
    );
    assert_eq!(
        aggregate_exit(
            false,
            &[
                StepState::Succeeded,
                StepState::Skipped {
                    reason: "dependency".to_owned(),
                }
            ]
        ),
        AppExitCode::Success
    );
}

#[test]
fn skipped_and_cancelled_reasons_survive_json_round_trip() {
    for state in [
        StepState::Skipped {
            reason: "prepare failed".to_owned(),
        },
        StepState::Cancelled {
            reason: "ctrl-c".to_owned(),
        },
    ] {
        let json = serde_json::to_vec(&state).expect("serialize state");
        assert_eq!(
            serde_json::from_slice::<StepState>(&json).expect("deserialize state"),
            state
        );
    }
}

#[test]
fn rewrites_existing_run_json_with_monotonic_versions() {
    let temp = tempdir().expect("temp dir");
    let mut store = RunStore::create(temp.path()).expect("create store");
    let _: &RunLease = store.lease();
    let mut versions = Vec::new();
    for state in [StepState::Pending, StepState::Ready, StepState::Running] {
        store.transition("v8.prepare", state).expect("transition");
        versions.push(run_json(&store)["version"].as_u64().expect("version"));
    }
    assert!(versions.windows(2).all(|pair| pair[0] < pair[1]));
    assert!(!fs::read_dir(store.root())
        .expect("run directory")
        .filter_map(Result::ok)
        .any(|entry| entry.file_name().to_string_lossy().ends_with(".tmp")));
}

#[test]
fn failed_staged_publication_preserves_previous_artifact() {
    let temp = tempdir().expect("temp dir");
    let mut store = RunStore::create(temp.path()).expect("create store");
    let prepared = store.root().join("prepared");
    fs::create_dir_all(&prepared).expect("prepared dir");
    let target = prepared.join("prepared.dt");
    fs::write(&target, b"published").expect("old artifact");
    let missing_stage = store.root().join("staging/missing.dt");

    assert!(store
        .publish_artifact(&missing_stage, Path::new("prepared/prepared.dt"))
        .is_err());
    assert_eq!(fs::read(&target).expect("preserved artifact"), b"published");
}

#[test]
fn publication_rejects_source_and_target_escape() {
    let temp = tempdir().expect("temp dir");
    let outside = temp.path().join("outside.dt");
    fs::write(&outside, b"outside").expect("outside stage");
    let mut store = RunStore::create(&temp.path().join("build")).expect("create store");
    let inside = store.root().join("inside.dt");
    fs::write(&inside, b"inside").expect("inside stage");

    assert!(matches!(
        store.publish_artifact(&outside, Path::new("prepared/prepared.dt")),
        Err(RunStoreError::PathEscape { .. })
    ));
    assert!(matches!(
        store.publish_artifact(&inside, Path::new("../escaped.dt")),
        Err(RunStoreError::PathEscape { .. })
    ));
}

#[cfg(windows)]
#[test]
fn publication_rejects_junction_escape() {
    let temp = tempdir().expect("temp dir");
    let outside = temp.path().join("outside");
    fs::create_dir(&outside).expect("outside dir");
    fs::write(outside.join("stage.dt"), b"outside").expect("outside stage");
    let mut store = RunStore::create(&temp.path().join("build")).expect("create store");
    let junction = store.root().join("staging-link");
    let status = Command::new("cmd")
        .args(["/c", "mklink", "/J"])
        .arg(&junction)
        .arg(&outside)
        .status()
        .expect("create junction");
    assert!(status.success());

    assert!(matches!(
        store.publish_artifact(
            &junction.join("stage.dt"),
            Path::new("prepared/prepared.dt")
        ),
        Err(RunStoreError::PathEscape { .. })
    ));
}

#[test]
fn cleanup_deletes_only_registered_database_payloads() {
    let temp = tempdir().expect("temp dir");
    let mut store = RunStore::create(temp.path()).expect("create store");
    let payload = store.root().join("prepared/1Cv8.1CD");
    let ibcmd = store.root().join("ibcmd-data");
    let seed = store.root().join("seed/1Cv8.1CD");
    let log = store.root().join("steps/prepare/stdout.log");
    write_file(&payload, b"database");
    write_file(&ibcmd.join("data.bin"), b"database");
    write_file(&seed, b"seed");
    write_file(&log, b"log");
    store
        .register_infobase(DatabasePayloadKind::PreparedOneCd, &payload)
        .expect("register prepared");
    store
        .register_infobase(DatabasePayloadKind::IbcmdData, &ibcmd)
        .expect("register ibcmd");

    let outcome = store.cleanup_infobases().expect("cleanup");
    assert!(outcome.remaining.is_empty());
    assert!(!payload.exists());
    assert!(!ibcmd.exists());
    assert_eq!(fs::read(seed).expect("seed preserved"), b"seed");
    assert_eq!(fs::read(log).expect("log preserved"), b"log");
}

#[test]
fn cleanup_failure_changes_success_to_infra_and_records_remaining_path() {
    let temp = tempdir().expect("temp dir");
    let mut store = RunStore::create(temp.path()).expect("create store");
    let payload = store.root().join("prepared/prepared.dt");
    write_file(&payload, b"database");
    store
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .expect("register dump");
    fs::remove_file(&payload).expect("replace file");
    fs::create_dir(&payload).expect("directory at file path");

    assert_eq!(
        store
            .finish(AppExitCode::Success, false)
            .expect("finish persists failure"),
        AppExitCode::Infra
    );
    let json = run_json(&store);
    assert_eq!(json["terminal_exit"], "infra");
    assert_eq!(json["cleanup"]["remaining"][0], "prepared/prepared.dt");
}

#[test]
fn active_lease_blocks_reconciliation_then_terminal_run_is_cleaned() {
    let temp = tempdir().expect("temp dir");
    let mut active = RunStore::create(temp.path()).expect("create store");
    let payload = active.root().join("prepared/prepared.dt");
    write_file(&payload, b"database");
    active
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .expect("register dump");
    active
        .finish(AppExitCode::Test, true)
        .expect("terminal retained run");

    let report = RunStore::reconcile(temp.path()).expect("active reconcile");
    assert_eq!(report.active, 1);
    assert!(payload.exists());
    drop(active);
    let report = RunStore::reconcile(temp.path()).expect("abandoned reconcile");
    assert_eq!(report.cleaned, 1);
    assert!(!payload.exists());
}

#[test]
fn registration_rejects_arbitrary_database_paths() {
    let temp = tempdir().expect("temp dir");
    let mut store = RunStore::create(temp.path()).expect("create store");
    let seed = store.root().join("seed/1Cv8.1CD");
    write_file(&seed, b"seed");
    assert!(matches!(
        store.register_infobase(DatabasePayloadKind::PreparedOneCd, &seed),
        Err(RunStoreError::InvalidDatabasePath { .. })
    ));
}

#[test]
fn run_json_never_contains_secret_bearing_exec_details() {
    let temp = tempdir().expect("temp dir");
    let mut config = resolved_config();
    config.pipelines.insert(
        "ci".to_owned(),
        PipelineConfig {
            steps: vec![StepSpec::Exec(ExecSpec {
                command: PathBuf::from("command-secret"),
                args: vec!["argument-secret".to_owned()],
                cwd: PathBuf::from("cwd-secret"),
                env: BTreeMap::from([("TOKEN".to_owned(), SecretString::new("env-secret"))]),
                timeout: None,
            })],
        },
    );
    let plan = Planner::build(&config, "ci").expect("plan");
    let store = RunStore::create(temp.path()).expect("store");
    store.write_plan(&plan).expect("write plan");
    let run = fs::read_to_string(store.root().join("run.json")).expect("run json");
    for secret in [
        "command-secret",
        "argument-secret",
        "cwd-secret",
        "env-secret",
    ] {
        assert!(!run.contains(secret));
    }
}

#[derive(Clone)]
struct TestEnv(BTreeMap<String, String>);

impl EnvSource for TestEnv {
    fn get(&self, name: &str) -> Result<Option<String>, EnvError> {
        Ok(self.0.get(name).cloned())
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

fn resolved_config() -> v8_ci::config::ResolvedConfig {
    let fixtures = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/config");
    let env = TestEnv(BTreeMap::from([
        (
            "FILE_SEED".to_owned(),
            fixtures.join("base.1CD").to_string_lossy().into_owned(),
        ),
        ("FILE_PASSWORD".to_owned(), "config-secret".to_owned()),
    ]));
    let mut policy = HostPolicy::deny_all();
    policy.allowed_env = BTreeSet::from(["FILE_SEED".to_owned(), "FILE_PASSWORD".to_owned()]);
    let raw = load_config(&fixtures.join("minimal-file.yaml"), &env).expect("load config");
    resolve_config(raw, Selection::default(), &policy).expect("resolve config")
}

fn run_json(store: &RunStore) -> serde_json::Value {
    serde_json::from_slice(&fs::read(store.root().join("run.json")).expect("read run json"))
        .expect("parse run json")
}

fn write_file(path: &Path, contents: &[u8]) {
    fs::create_dir_all(path.parent().expect("parent")).expect("create parent");
    fs::write(path, contents).expect("write file");
}
