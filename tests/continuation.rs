use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::fs;
use std::time::Duration;
use v8_ci::ci_context::{CiContext, CiProvider, ProjectIdentity, RefKind};
use v8_ci::config::ContinuationPolicy;
use v8_ci::config::{
    CanonicalConfigSnapshot, EnvError, EnvSource, HostPolicy, RedactionSet, Selection, load_config,
    resolve_config,
};
use v8_ci::continuation::{
    AttemptId, GenerationState, GenerationStore, RecoveryAction, ReservationIdentity,
    ReservationResource, ReservationStore, TrustedBinaryIdentity, verify_trusted_binary,
};
use v8_ci::domain::{ExecutablePlanSnapshotV1, StateReason, StepState, continuation_allows};
use v8_ci::planner::Planner;
use v8_ci::run_store::RunStore;
use v8_ci::scheduler::StepExecutionOutcome;

#[test]
fn ambiguous_outcomes_allow_only_diagnostic_notify_and_cleanup() {
    for state in [
        StepState::InfraFailed,
        StepState::Cancelled {
            reason: StateReason::new(v8_ci::domain::ReasonCode::Cancelled, "cancelled"),
        },
    ] {
        assert!(!continuation_allows("report.publish", [state.clone()]));
        assert!(!continuation_allows("v8.make.cf", [state.clone()]));
        assert!(!continuation_allows("release.publish", [state.clone()]));
        assert!(continuation_allows("notify.send", [state.clone()]));
        assert!(continuation_allows("v8.cleanup", [state]));
    }
    assert!(continuation_allows(
        "report.publish",
        [StepState::TestFailed]
    ));
}

fn policy(root: &std::path::Path, manifest: &std::path::Path) -> ContinuationPolicy {
    ContinuationPolicy {
        managed_state_roots: BTreeMap::from([("default".to_owned(), root.join("state"))]),
        ci_export_roots: vec![root.join("exports")],
        durable_lock_root: root.join("locks"),
        runner_instance_id: "test-runner".to_owned(),
        process_lease: Duration::from_secs(30),
        max_handoff_bytes: 1024 * 1024,
        max_handoff_files: 32,
        max_handoff_file_bytes: 512 * 1024,
        trusted_tool_roots: vec![root.join("tools")],
        trusted_release_manifest: manifest.to_path_buf(),
    }
}

#[derive(Clone)]
struct NoEnv;

impl EnvSource for NoEnv {
    fn get(&self, _name: &str) -> Result<Option<String>, EnvError> {
        Ok(None)
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

fn context() -> CiContext {
    CiContext {
        provider: CiProvider::Gitflic,
        project: ProjectIdentity::new("https://gitflic.ru", "rt-vt", "sppr").unwrap(),
        pipeline_id: "412".to_owned(),
        pipeline_number: Some("412".to_owned()),
        logical_job_name: Some("v8_ci".to_owned()),
        commit_sha: "aed7619e2995".to_owned(),
        ref_name: "develop".to_owned(),
        ref_kind: RefKind::Branch,
        source: Some("push".to_owned()),
        actor: Some("tester".to_owned()),
        pipeline_url: Some(
            "https://gitflic.ru/project/rt-vt/sppr/pipeline/412"
                .parse()
                .unwrap(),
        ),
    }
}

fn executable_identity() -> TrustedBinaryIdentity {
    TrustedBinaryIdentity {
        product: env!("CARGO_PKG_NAME").to_owned(),
        version: env!("CARGO_PKG_VERSION").parse().unwrap(),
        sha256: "a".repeat(64),
        canonical_path: std::env::current_exe().unwrap(),
    }
}

fn simple_plan(root: &std::path::Path) -> v8_ci::domain::Plan {
    let config_path = root.join("v8ci.yaml");
    fs::write(
        &config_path,
        "version: 1\ninfobase: { type: file }\npipelines: { ci: [v8.prepare] }\n",
    )
    .unwrap();
    let raw = load_config(&config_path, &NoEnv).unwrap();
    let resolved = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
    Planner::build(&resolved, "ci").unwrap()
}

#[test]
fn managed_run_binds_immutable_context_config_plan_runner_and_binary() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    fs::create_dir_all(temp.path().join("locks")).unwrap();
    let manifest = temp.path().join("release.json");
    let policy = policy(temp.path(), &manifest);
    let context = context();
    let plan = simple_plan(temp.path());
    let executable = ExecutablePlanSnapshotV1::from_plan(&plan);
    let snapshot = CanonicalConfigSnapshot::new(
        2,
        temp.path().to_path_buf(),
        None,
        "ci".to_owned(),
        serde_json::json!({"pipeline": "ci"}),
        [],
        [],
    )
    .unwrap();
    let mut store = RunStore::create_invocation(
        &policy,
        "default",
        &context,
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    let identity = store.bind_plan(&snapshot, &executable, &plan).unwrap();
    let locator = store.locator().unwrap().clone();
    let root = store.root().to_path_buf();
    assert_eq!(
        fs::read_dir(root.parent().unwrap().join(".index"))
            .unwrap()
            .count(),
        1
    );
    drop(store);

    let (opened, restored, _) = RunStore::open_managed(
        &policy,
        &locator,
        &identity,
        &context,
        RedactionSet::default(),
    )
    .unwrap();
    assert_eq!(restored.nodes().len(), plan.nodes().len());
    drop(opened);

    let mut foreign = identity.clone();
    foreign.commit_sha = "b".repeat(12);
    assert!(
        RunStore::open_managed(
            &policy,
            &locator,
            &foreign,
            &context,
            RedactionSet::default(),
        )
        .is_err()
    );

    let original = fs::read(root.join("plan.json")).unwrap();
    fs::write(root.join("plan.json"), b"{}").unwrap();
    assert!(
        RunStore::open_managed(
            &policy,
            &locator,
            &identity,
            &context,
            RedactionSet::default(),
        )
        .is_err()
    );
    fs::write(root.join("plan.json"), original).unwrap();

    let original = fs::read(root.join("executable-plan.json")).unwrap();
    fs::write(root.join("executable-plan.json"), b"{}").unwrap();
    assert!(
        RunStore::open_managed(
            &policy,
            &locator,
            &identity,
            &context,
            RedactionSet::default(),
        )
        .is_err()
    );
    fs::write(root.join("executable-plan.json"), original).unwrap();

    let mut changed_context = context.clone();
    changed_context.ref_name = "foreign".to_owned();
    assert!(
        RunStore::open_managed(
            &policy,
            &locator,
            &identity,
            &changed_context,
            RedactionSet::default(),
        )
        .is_err()
    );
}

#[test]
fn provisional_invocation_exists_before_config_binding_and_can_enter_cleanup_pending() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path(), &temp.path().join("release.json"));
    let mut store = RunStore::create_invocation(
        &policy,
        "default",
        &context(),
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();

    assert!(store.root().join("ci-context.json").is_file());
    assert!(store.root().join("identity.json").is_file());
    assert!(!store.root().join("config.snapshot.json").exists());
    let identity: serde_json::Value =
        serde_json::from_slice(&fs::read(store.root().join("identity.json")).unwrap()).unwrap();
    assert!(identity.get("config_fingerprint").is_none());
    assert!(identity.get("plan_sha256").is_none());

    store
        .mark_cleanup_pending("config.yaml", "malformed project YAML")
        .unwrap();
    assert_eq!(store.lifecycle_name(), "cleanup-pending");
}

#[test]
fn failed_binary_bootstrap_creates_no_managed_invocation() {
    let temp = tempfile::tempdir().unwrap();
    let state = temp.path().join("state");
    fs::create_dir_all(&state).unwrap();
    fs::write(temp.path().join("release.json"), "{}").unwrap();
    let result = RunStore::bootstrap_invocation(
        &std::env::current_exe().unwrap(),
        &policy(temp.path(), &temp.path().join("release.json")),
        "default",
        &context(),
        RedactionSet::default(),
    );
    assert!(result.is_err());
    assert!(fs::read_dir(state).unwrap().next().is_none());
}

#[test]
fn public_cleanup_releases_matching_managed_reservation() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    fs::create_dir_all(temp.path().join("locks")).unwrap();
    let policy = policy(temp.path(), &temp.path().join("release.json"));
    let context = context();
    let plan = simple_plan(temp.path());
    let executable = ExecutablePlanSnapshotV1::from_plan(&plan);
    let snapshot = CanonicalConfigSnapshot::new(
        2,
        temp.path().to_path_buf(),
        None,
        "ci".to_owned(),
        serde_json::json!({}),
        [],
        [],
    )
    .unwrap();
    let mut store = RunStore::create_invocation(
        &policy,
        "default",
        &context,
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    let owner = store.bind_plan(&snapshot, &executable, &plan).unwrap();
    let resource = ReservationResource::File {
        resource_id: format!("{}-prepared", owner.run_id),
    };
    store.claim_reservation("file", resource.clone()).unwrap();

    assert_eq!(
        v8_ci::steps::cleanup::execute(&mut store),
        StepExecutionOutcome::Succeeded
    );
    drop(store);
    assert!(
        ReservationStore::open(&policy.durable_lock_root)
            .unwrap()
            .claim(
                ReservationIdentity {
                    run: {
                        let mut foreign = owner;
                        foreign.run_id = "foreign-run".to_owned();
                        foreign
                    },
                },
                "file".to_owned(),
                resource,
            )
            .is_ok()
    );
}

#[test]
fn automatic_cleanup_lookup_excludes_cleanup_disabled_runs() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    fs::create_dir_all(temp.path().join("locks")).unwrap();
    let policy = policy(temp.path(), &temp.path().join("release.json"));
    let context = context();
    let plan = simple_plan(temp.path());
    let executable = ExecutablePlanSnapshotV1::from_plan(&plan);
    let snapshot = CanonicalConfigSnapshot::new(
        2,
        temp.path().to_path_buf(),
        None,
        "ci".to_owned(),
        serde_json::json!({"cleanup": {"enabled": false}}),
        [],
        [],
    )
    .unwrap();
    let mut store = RunStore::create_invocation(
        &policy,
        "default",
        &context,
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    store.bind_plan(&snapshot, &executable, &plan).unwrap();
    drop(store);

    assert!(RunStore::locate_cleanup_candidate(&policy, &context).is_err());
}

#[test]
fn exactly_one_concurrent_attempt_claims_generation_and_replay_is_rejected() {
    use std::sync::{Arc, Barrier};
    use std::thread;

    let temp = tempfile::tempdir().unwrap();
    let record = GenerationStore::initialize(temp.path()).unwrap();
    let store = Arc::new(GenerationStore::open(temp.path()).unwrap());
    let barrier = Arc::new(Barrier::new(3));
    let handles = (0..2)
        .map(|_| {
            let store = store.clone();
            let barrier = barrier.clone();
            let nonce = record.nonce.clone();
            thread::spawn(move || {
                barrier.wait();
                store.claim(1, &nonce, Duration::from_secs(30))
            })
        })
        .collect::<Vec<_>>();
    barrier.wait();
    let results = handles
        .into_iter()
        .map(|handle| handle.join().unwrap())
        .collect::<Vec<_>>();
    assert_eq!(results.iter().filter(|result| result.is_ok()).count(), 1);
    let lease = results.into_iter().find_map(Result::ok).unwrap();
    store.mark_executing(&lease, 4).unwrap();
    store.mark_handoff_pending(&lease, "a".repeat(64)).unwrap();
    assert!(matches!(
        store.reconcile(u128::MAX).unwrap(),
        RecoveryAction::ExportOnly { .. }
    ));
    assert!(
        store
            .recover_expired_attempt(AttemptId::new(), Duration::from_secs(30), u128::MAX)
            .is_err()
    );
    let lease = store
        .recover_expired_attempt(lease.attempt_id, Duration::from_secs(30), u128::MAX)
        .unwrap();
    store.mark_exported(&lease).unwrap();
    assert_eq!(store.record().unwrap().state, GenerationState::Exported);
    assert!(
        store
            .claim(1, &record.nonce, Duration::from_secs(30))
            .is_err()
    );
    let next = store.next_ready(1).unwrap();
    assert_eq!(next.generation, 2);
    assert_ne!(next.nonce, record.nonce);
    assert!(
        store
            .claim(1, &record.nonce, Duration::from_secs(30))
            .is_err()
    );
}

#[test]
fn expired_generation_claim_is_recovered_for_the_exact_handoff() {
    let temp = tempfile::tempdir().unwrap();
    let record = GenerationStore::initialize(temp.path()).unwrap();
    let store = GenerationStore::open(temp.path()).unwrap();
    let lease = store
        .claim(1, &record.nonce, Duration::from_secs(30))
        .unwrap();
    store.mark_executing(&lease, 2).unwrap();

    let recovered = store
        .claim_or_recover(1, &record.nonce, Duration::from_secs(30), u128::MAX)
        .unwrap();

    assert!(matches!(
        recovered.action,
        RecoveryAction::ResumeJournal { cursor: 2, .. }
    ));
    assert_eq!(recovered.lease.attempt_id, lease.attempt_id);
}

#[test]
fn active_generation_lease_can_be_renewed_during_a_long_segment() {
    let temp = tempfile::tempdir().unwrap();
    let record = GenerationStore::initialize(temp.path()).unwrap();
    let store = GenerationStore::open(temp.path()).unwrap();
    let lease = store
        .claim(1, &record.nonce, Duration::from_secs(30))
        .unwrap();
    store.mark_executing(&lease, 1).unwrap();

    let renewed = store.renew(&lease, Duration::from_secs(60)).unwrap();

    assert_eq!(renewed.attempt_id, lease.attempt_id);
    assert!(renewed.deadline_unix_ms > lease.deadline_unix_ms);
    assert!(matches!(
        store.reconcile(lease.deadline_unix_ms + 1),
        Err(v8_ci::continuation::GenerationError::LeaseActive)
    ));
}

#[test]
fn exported_generation_is_advanced_atomically_and_legacy_state_recovers() {
    let temp = tempfile::tempdir().unwrap();
    let record = GenerationStore::initialize(temp.path()).unwrap();
    let store = GenerationStore::open(temp.path()).unwrap();
    let lease = store
        .claim(1, &record.nonce, Duration::from_secs(30))
        .unwrap();
    store.mark_executing(&lease, 1).unwrap();
    store.mark_handoff_pending(&lease, "a".repeat(64)).unwrap();

    let next = store.complete_export(&lease).unwrap();

    assert_eq!(next.state, GenerationState::Ready);
    assert_eq!(next.generation, 2);
    assert_ne!(next.nonce, record.nonce);

    let second_lease = store
        .claim(2, &next.nonce, Duration::from_secs(30))
        .unwrap();
    store.mark_executing(&second_lease, 2).unwrap();
    store
        .mark_handoff_pending(&second_lease, "b".repeat(64))
        .unwrap();
    store.mark_exported(&second_lease).unwrap();

    assert_eq!(store.reconcile(u128::MAX).unwrap(), RecoveryAction::None);
    assert_eq!(store.record().unwrap().generation, 3);
    assert_eq!(store.record().unwrap().state, GenerationState::Ready);
}

#[test]
fn trusted_bootstrap_accepts_only_exact_pinned_binary() {
    let temp = tempfile::tempdir().unwrap();
    let tools = temp.path().join("tools");
    fs::create_dir_all(&tools).unwrap();
    let binary = tools.join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
    fs::copy(std::env::current_exe().unwrap(), &binary).unwrap();
    let digest = format!("{:x}", Sha256::digest(fs::read(&binary).unwrap()));
    let manifest = temp.path().join("release.json");
    fs::write(
        &manifest,
        serde_json::json!({
            "product": env!("CARGO_PKG_NAME"),
            "version": env!("CARGO_PKG_VERSION"),
            "sha256": digest,
        })
        .to_string(),
    )
    .unwrap();

    let trusted = verify_trusted_binary(&binary, &policy(temp.path(), &manifest)).unwrap();
    assert_eq!(trusted.sha256, digest);

    let wrong_manifest = temp.path().join("wrong-release.json");
    fs::write(
        &wrong_manifest,
        serde_json::json!({
            "product": env!("CARGO_PKG_NAME"),
            "version": "999.0.0",
            "sha256": digest,
        })
        .to_string(),
    )
    .unwrap();
    assert!(verify_trusted_binary(&binary, &policy(temp.path(), &wrong_manifest)).is_err());

    let wrong_digest_manifest = temp.path().join("wrong-digest-release.json");
    fs::write(
        &wrong_digest_manifest,
        serde_json::json!({
            "product": env!("CARGO_PKG_NAME"),
            "version": env!("CARGO_PKG_VERSION"),
            "sha256": "0".repeat(64),
        })
        .to_string(),
    )
    .unwrap();
    assert!(verify_trusted_binary(&binary, &policy(temp.path(), &wrong_digest_manifest)).is_err());

    let outside = temp.path().join(if cfg!(windows) {
        "outside.exe"
    } else {
        "outside"
    });
    fs::copy(&binary, &outside).unwrap();
    assert!(verify_trusted_binary(&outside, &policy(temp.path(), &manifest)).is_err());
}

#[cfg(windows)]
#[test]
fn trusted_bootstrap_rejects_world_writable_acl() {
    use std::process::Command;

    let temp = tempfile::tempdir().unwrap();
    let tools = temp.path().join("tools");
    fs::create_dir_all(&tools).unwrap();
    let binary = tools.join("v8-ci.exe");
    fs::copy(std::env::current_exe().unwrap(), &binary).unwrap();
    let digest = format!("{:x}", Sha256::digest(fs::read(&binary).unwrap()));
    let manifest = temp.path().join("release.json");
    fs::write(
        &manifest,
        serde_json::json!({
            "product": env!("CARGO_PKG_NAME"),
            "version": env!("CARGO_PKG_VERSION"),
            "sha256": digest,
        })
        .to_string(),
    )
    .unwrap();
    let status = Command::new("icacls")
        .arg(&binary)
        .args(["/grant", "*S-1-1-0:(F)"])
        .status()
        .unwrap();
    assert!(status.success());
    assert!(verify_trusted_binary(&binary, &policy(temp.path(), &manifest)).is_err());
}

#[cfg(unix)]
#[test]
fn trusted_bootstrap_rejects_writable_or_symlinked_binary() {
    use std::os::unix::fs::{PermissionsExt, symlink};

    let temp = tempfile::tempdir().unwrap();
    let tools = temp.path().join("tools");
    fs::create_dir_all(&tools).unwrap();
    let binary = tools.join("v8-ci");
    fs::copy(std::env::current_exe().unwrap(), &binary).unwrap();
    fs::set_permissions(&binary, fs::Permissions::from_mode(0o777)).unwrap();
    let digest = format!("{:x}", Sha256::digest(fs::read(&binary).unwrap()));
    let manifest = temp.path().join("release.json");
    fs::write(
        &manifest,
        serde_json::json!({
            "product": env!("CARGO_PKG_NAME"),
            "version": env!("CARGO_PKG_VERSION"),
            "sha256": digest,
        })
        .to_string(),
    )
    .unwrap();
    assert!(verify_trusted_binary(&binary, &policy(temp.path(), &manifest)).is_err());

    fs::set_permissions(&binary, fs::Permissions::from_mode(0o700)).unwrap();
    let link = tools.join("linked-v8-ci");
    symlink(&binary, &link).unwrap();
    assert!(verify_trusted_binary(&link, &policy(temp.path(), &manifest)).is_err());
}
