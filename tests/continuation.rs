use assert_cmd::Command;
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
use v8_ci::domain::{
    Completion, ExecutablePlanSnapshotV1, StateReason, StepId, StepState, continuation_allows,
};
use v8_ci::planner::Planner;
use v8_ci::run_store::{CleanActionOutcome, CleanOptions, RunStore};
use v8_ci::scheduler::StepExecutionOutcome;

#[test]
fn graph_managed_run_restores_execution_and_forward_dependency_prefix() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    fs::create_dir_all(temp.path().join("locks")).unwrap();
    let config_path = temp.path().join("v8ci.yaml");
    fs::write(&config_path, "version: 2\nscheduling: { max_parallel: 2 }\ninfobase: { type: file }\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.test.yaxunit]\n    - step: v8.test.yaxunit\n      needs: [v8.prepare]\n    - v8.cleanup\n").unwrap();
    let raw = load_config(&config_path, &NoEnv).unwrap();
    let selection = Selection {
        profile: None,
        pipeline: Some("ci".into()),
    };
    let snapshot = raw.canonical_snapshot(&selection).unwrap();
    let config = resolve_config(raw, selection, &HostPolicy::deny_all()).unwrap();
    let plan = Planner::build(&config, "ci").unwrap();
    let executable = v8_ci::domain::ExecutablePlanSnapshot::from_plan(&plan);
    let policy = policy(temp.path());
    let mut store = RunStore::create_invocation(
        &policy,
        "default",
        &context(),
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    let identity = store.bind_plan(&snapshot, &executable, &plan).unwrap();
    let locator = store.locator().unwrap().clone();
    let marker = store.root().join("staging/cf/v8.syntax/session-barrier.cf");
    store
        .begin_consumer_server_barrier("v8.syntax", "Srvr=test;Ref=syntax", &marker)
        .unwrap();
    store
        .advance_consumer_server_barrier("v8.syntax", v8_ci::run_store::ServerBarrierPhase::Denied)
        .unwrap();
    drop(store);
    let (mut reopened, restored, _) = RunStore::open_managed(
        &policy,
        &locator,
        &identity,
        &context(),
        RedactionSet::default(),
    )
    .unwrap();
    assert!(!reopened.consumer_resources_quiescent());
    assert!(reopened.cleanup_consumer_infobases("v8.syntax").is_err());
    assert_eq!(
        reopened.group_server_barriers()["v8.syntax"].phase,
        v8_ci::run_store::ServerBarrierPhase::Denied
    );
    reopened.clear_consumer_server_barrier("v8.syntax").unwrap();
    assert!(reopened.consumer_resources_quiescent());
    assert_eq!(restored.execution().max_parallel, 2);
    assert_eq!(
        restored.execution().mode,
        v8_ci::config::PipelineExecutionMode::Graph
    );
    assert_eq!(
        restored
            .prefix_through(&StepId::new("v8.syntax"))
            .unwrap()
            .nodes
            .len(),
        3
    );
}

#[test]
fn legacy_release_plan_continues_with_current_cf_artifact_contract() {
    let bytes = include_bytes!("fixtures/legacy-release-archive-executable-plan.json");
    let bytes = bytes.strip_suffix(b"\n").unwrap_or(bytes);
    let executable = ExecutablePlanSnapshotV1::decode_strict(bytes).unwrap();
    let plan = executable.clone().into_plan().unwrap();

    assert_eq!(
        plan.ready_after(&[Completion::artifact_succeeded(StepId::new("v8.make.cf"))]),
        vec![StepId::new("release.publish")]
    );

    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    fs::create_dir_all(temp.path().join("locks")).unwrap();
    let policy = policy(temp.path());
    let context = context();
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
    drop(store);

    let (_store, restored, _) = RunStore::open_managed(
        &policy,
        &locator,
        &identity,
        &context,
        RedactionSet::default(),
    )
    .unwrap();
    assert_eq!(restored.nodes().len(), 2);
}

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

fn policy(root: &std::path::Path) -> ContinuationPolicy {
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
        project: ProjectIdentity::new("https://gitflic.ru", "Kyrales", "example-project")
            .unwrap(),
        pipeline_id: "412".to_owned(),
        pipeline_number: Some("412".to_owned()),
        logical_job_name: Some("v8_ci".to_owned()),
        commit_sha: "aed7619e2995".to_owned(),
        ref_name: "develop".to_owned(),
        ref_kind: RefKind::Branch,
        source: Some("push".to_owned()),
        actor: Some("tester".to_owned()),
        pipeline_url: Some(
            "https://gitflic.ru/project/Kyrales/example-project/pipeline/412"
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

fn terminal_store(policy: &ContinuationPolicy, retained: bool) -> RunStore {
    let root = policy.managed_state_roots["default"].parent().unwrap();
    let plan = simple_plan(root);
    let executable = ExecutablePlanSnapshotV1::from_plan(&plan);
    let snapshot = CanonicalConfigSnapshot::new(
        2,
        root.to_path_buf(),
        None,
        "ci".to_owned(),
        serde_json::json!({"pipeline": "ci"}),
        [],
        [],
    )
    .unwrap();
    let mut store = RunStore::create_invocation(
        policy,
        "default",
        &context(),
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    store.bind_plan(&snapshot, &executable, &plan).unwrap();
    store
        .finish_with_retention(v8_ci::domain::AppExitCode::Success, retained)
        .unwrap();
    store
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
    let policy = policy(temp.path());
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
fn legacy_persisted_gitflic_context_with_job_name_continues_and_rejects_tampering() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    fs::create_dir_all(temp.path().join("locks")).unwrap();
    let policy = policy(temp.path());
    let legacy_context = context();
    assert_eq!(legacy_context.logical_job_name.as_deref(), Some("v8_ci"));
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
        &legacy_context,
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    let identity = store.bind_plan(&snapshot, &executable, &plan).unwrap();
    let locator = store.locator().unwrap().clone();
    let bound_root = store.root().to_path_buf();
    drop(store);

    let mut continuation_context = legacy_context.clone();
    continuation_context.logical_job_name = None;

    let (reopened, restored, _) = RunStore::open_managed(
        &policy,
        &locator,
        &identity,
        &continuation_context,
        RedactionSet::default(),
    )
    .expect("legacy persisted GitFlic context with logical_job_name must remain readable when pipeline identity matches");
    assert_eq!(restored.nodes().len(), plan.nodes().len());
    drop(reopened);

    let mut provisional_context = legacy_context.clone();
    provisional_context.pipeline_id = "413".to_owned();
    let provisional_store = RunStore::create_invocation(
        &policy,
        "default",
        &provisional_context,
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    let provisional_locator = provisional_store.locator().unwrap().clone();
    let provisional_root = provisional_store.root().to_path_buf();
    let provisional_identity = match RunStore::locate_cleanup_candidate(&policy, &provisional_context)
    {
        Ok(v8_ci::run_store::CleanupCandidate::Provisional { identity, .. }) => identity,
        _ => panic!("expected provisional candidate before drop"),
    };
    drop(provisional_store);

    let mut continuation_provisional = provisional_context.clone();
    continuation_provisional.logical_job_name = None;
    let opened_provisional = RunStore::open_provisional(
        &policy,
        &provisional_locator,
        &provisional_identity,
        &continuation_provisional,
        RedactionSet::default(),
    )
    .expect("legacy provisional GitFlic context with logical_job_name must remain readable");
    drop(opened_provisional);

    let tamper_context_file = |run_root: &std::path::Path| {
        let context_path = run_root.join("ci-context.json");
        let mut persisted: CiContext =
            serde_json::from_slice(&fs::read(&context_path).unwrap()).unwrap();
        persisted.logical_job_name = Some("tampered".to_owned());
        fs::write(&context_path, serde_json::to_vec(&persisted).unwrap()).unwrap();
    };

    tamper_context_file(&bound_root);
    let bound_error = RunStore::open_managed(
        &policy,
        &locator,
        &identity,
        &continuation_context,
        RedactionSet::default(),
    )
    .err()
    .expect("tampered persisted ci-context.json must be rejected")
    .to_string();
    assert!(
        bound_error.contains("ci_context_sha256 integrity mismatch"),
        "unexpected error: {bound_error}"
    );

    tamper_context_file(&provisional_root);
    let provisional_error = RunStore::open_provisional(
        &policy,
        &provisional_locator,
        &provisional_identity,
        &continuation_provisional,
        RedactionSet::default(),
    )
    .err()
    .expect("tampered provisional ci-context.json must be rejected")
    .to_string();
    assert!(
        provisional_error.contains("ci_context_sha256 integrity mismatch"),
        "unexpected error: {provisional_error}"
    );
}

#[test]
fn managed_identity_errors_identify_failed_check_without_leaking_values() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    fs::create_dir_all(temp.path().join("locks")).unwrap();
    let policy = policy(temp.path());
    let mut base_context = context();
    base_context.logical_job_name = None;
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
        &base_context,
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    let identity = store.bind_plan(&snapshot, &executable, &plan).unwrap();
    let locator = store.locator().unwrap().clone();
    let root = store.root().to_path_buf();
    drop(store);

    let mut bad_ref = base_context.clone();
    bad_ref.ref_name = "secret-branch-marker".to_owned();
    let ref_err = RunStore::open_managed(&policy, &locator, &identity, &bad_ref, RedactionSet::default())
        .err()
        .unwrap()
        .to_string();
    assert!(ref_err.contains("ci_context.ref_name mismatch"), "{ref_err}");
    assert!(!ref_err.contains("secret-branch-marker"), "{ref_err}");

    let mut bad_sha = base_context.clone();
    bad_sha.commit_sha = "deadbeef12345678".to_owned();
    let locate_sha_err = RunStore::locate_managed(&policy, &bad_sha, &identity.run_id)
        .unwrap_err()
        .to_string();
    assert!(locate_sha_err.contains("commit_sha"), "{locate_sha_err}");
    assert!(!locate_sha_err.contains("deadbeef12345678"), "{locate_sha_err}");

    let open_sha_err = RunStore::open_managed(&policy, &locator, &identity, &bad_sha, RedactionSet::default())
        .err()
        .unwrap()
        .to_string();
    assert!(open_sha_err.contains("commit_sha"), "{open_sha_err}");
    assert!(!open_sha_err.contains("deadbeef12345678"), "{open_sha_err}");

    let mut wrong_runner_policy = policy.clone();
    wrong_runner_policy.runner_instance_id = "secret-runner-id".to_owned();
    let runner_err = RunStore::locate_managed(&wrong_runner_policy, &base_context, &identity.run_id)
        .unwrap_err()
        .to_string();
    assert!(runner_err.contains("runner_instance_id"), "{runner_err}");
    assert!(!runner_err.contains("secret-runner-id"), "{runner_err}");

    let mut wrong_pipeline = base_context.clone();
    wrong_pipeline.pipeline_id = "999999".to_owned();
    let locate_pipeline_err = RunStore::locate_managed(&policy, &wrong_pipeline, &identity.run_id)
        .unwrap_err()
        .to_string();
    assert!(
        locate_pipeline_err.contains("managed run not found in invocation index"),
        "{locate_pipeline_err}"
    );
    let open_pipeline_err = RunStore::open_managed(
        &policy,
        &locator,
        &identity,
        &wrong_pipeline,
        RedactionSet::default(),
    )
    .err()
    .unwrap()
    .to_string();
    assert!(
        open_pipeline_err.contains("ci_context.pipeline_id mismatch"),
        "{open_pipeline_err}"
    );

    let mut wrong_project = base_context.clone();
    wrong_project.project = ProjectIdentity::new("https://gitflic.ru", "other", "repo").unwrap();
    let open_project_err = RunStore::open_managed(
        &policy,
        &locator,
        &identity,
        &wrong_project,
        RedactionSet::default(),
    )
    .err()
    .unwrap()
    .to_string();
    assert!(
        open_project_err.contains("ci_context.project mismatch"),
        "{open_project_err}"
    );

    let original_plan = fs::read(root.join("plan.json")).unwrap();
    fs::write(root.join("plan.json"), b"{}").unwrap();
    let plan_err = RunStore::open_managed(&policy, &locator, &identity, &base_context, RedactionSet::default())
        .err()
        .unwrap()
        .to_string();
    assert!(plan_err.contains("plan.json"), "{plan_err}");
    fs::write(root.join("plan.json"), original_plan).unwrap();

    let original_exec = fs::read(root.join("executable-plan.json")).unwrap();
    fs::write(root.join("executable-plan.json"), b"{}").unwrap();
    let exec_err = RunStore::open_managed(&policy, &locator, &identity, &base_context, RedactionSet::default())
        .err()
        .unwrap()
        .to_string();
    assert!(exec_err.contains("executable-plan.json"), "{exec_err}");
    fs::write(root.join("executable-plan.json"), original_exec).unwrap();

    let original_snapshot = fs::read(root.join("config.snapshot.json")).unwrap();
    let mut corrupted_snapshot: serde_json::Value = serde_json::from_slice(&original_snapshot).unwrap();
    corrupted_snapshot["selected_pipeline"] = serde_json::json!("other");
    fs::write(
        root.join("config.snapshot.json"),
        serde_json::to_vec(&corrupted_snapshot).unwrap(),
    )
    .unwrap();
    let snapshot_err = RunStore::open_managed(&policy, &locator, &identity, &base_context, RedactionSet::default())
        .err()
        .unwrap()
        .to_string();
    assert!(snapshot_err.contains("config.snapshot.json"), "{snapshot_err}");
    fs::write(root.join("config.snapshot.json"), original_snapshot).unwrap();
}

#[test]
fn clean_removes_old_terminal_run_and_index() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    fs::create_dir_all(temp.path().join("locks")).unwrap();
    let policy = policy(temp.path());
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
        &context(),
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    store.bind_plan(&snapshot, &executable, &plan).unwrap();
    let run_root = store.root().to_path_buf();
    fs::create_dir_all(run_root.join("results")).unwrap();
    fs::write(run_root.join("results/report.bin"), b"report").unwrap();
    store
        .finish(v8_ci::domain::AppExitCode::Success, false)
        .unwrap();
    let locator = store.locator().unwrap().clone();
    let pipeline = run_root.parent().unwrap().to_path_buf();
    let project = pipeline.parent().unwrap().to_path_buf();
    let index = run_root
        .parent()
        .unwrap()
        .join(".index")
        .join(format!("{}.json", locator.run_id));
    drop(store);

    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();
    assert_eq!(report.removed, 1);
    assert!(report.removed_logical_bytes >= 6);
    assert_eq!(report.actions[0].outcome, CleanActionOutcome::Removed);
    assert!(!run_root.exists());
    assert!(!index.exists());
    assert!(!pipeline.exists());
    assert!(!project.exists());
}

#[test]
fn clean_uses_a_strict_completion_time_boundary() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let store = terminal_store(&policy, false);
    let run_root = store.root().to_path_buf();
    drop(store);
    let run_file = run_root.join("run.json");
    let mut record: serde_json::Value =
        serde_json::from_slice(&fs::read(&run_file).unwrap()).unwrap();
    record["started_unix_ms"] = serde_json::json!(100);
    record["duration_ms"] = serde_json::json!(100);
    fs::write(&run_file, serde_json::to_vec(&record).unwrap()).unwrap();

    let at_boundary = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: 200,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();
    assert_eq!(at_boundary.removed, 0);
    assert!(run_root.exists());

    let after_boundary = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: 201,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();
    assert_eq!(after_boundary.removed, 1);
    assert!(!run_root.exists());
}

#[test]
fn clean_removes_stale_unlocked_runs_created_by_an_older_binary() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    fs::create_dir_all(temp.path().join("locks")).unwrap();
    let policy = policy(temp.path());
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
    let older_binary = TrustedBinaryIdentity {
        version: "0.1.5".parse().unwrap(),
        sha256: "b".repeat(64),
        ..executable_identity()
    };
    let mut running = RunStore::create_invocation(
        &policy,
        "default",
        &context(),
        older_binary.clone(),
        RedactionSet::default(),
    )
    .unwrap();
    running.bind_plan(&snapshot, &executable, &plan).unwrap();
    let running_root = running.root().to_path_buf();
    drop(running);

    let mut pending = RunStore::create_invocation(
        &policy,
        "default",
        &context(),
        older_binary,
        RedactionSet::default(),
    )
    .unwrap();
    let pending_owner = pending.bind_plan(&snapshot, &executable, &plan).unwrap();
    let pending_resource = ReservationResource::File {
        resource_id: format!("{}-prepared", pending_owner.run_id),
    };
    pending
        .claim_reservation("file", pending_resource.clone())
        .unwrap();
    pending
        .mark_cleanup_pending("v8ci.yaml", "interrupted")
        .unwrap();
    let pending_root = pending.root().to_path_buf();
    drop(pending);

    let mut active = RunStore::create_invocation(
        &policy,
        "default",
        &context(),
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    active.bind_plan(&snapshot, &executable, &plan).unwrap();
    let active_root = active.root().to_path_buf();

    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();
    assert_eq!(report.removed, 2);
    assert!(!running_root.exists());
    assert!(!pending_root.exists());
    assert!(active_root.exists());
    let mut foreign = pending_owner;
    foreign.run_id = "foreign-run".to_owned();
    assert!(
        ReservationStore::open(&policy.durable_lock_root)
            .unwrap()
            .claim(
                ReservationIdentity::Managed { run: foreign },
                "file".to_owned(),
                pending_resource,
            )
            .is_ok()
    );
}

#[test]
fn clean_removes_stale_unlocked_provisional_run() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let mut provisional = RunStore::create_invocation(
        &policy,
        "default",
        &context(),
        TrustedBinaryIdentity {
            version: "0.1.5".parse().unwrap(),
            sha256: "b".repeat(64),
            ..executable_identity()
        },
        RedactionSet::default(),
    )
    .unwrap();
    provisional
        .mark_cleanup_pending("config.load", "interrupted")
        .unwrap();
    let run_root = provisional.root().to_path_buf();
    drop(provisional);

    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();

    assert_eq!(report.removed, 1);
    assert_eq!(report.failed, 0);
    assert!(!run_root.exists());
}

#[test]
fn clean_rejects_unknown_root_id() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    assert!(
        RunStore::clean_managed(
            &policy,
            &CleanOptions {
                run_id: None,
                completed_before_unix_ms: u128::MAX,
                root_id: Some("unknown".to_owned()),
                dry_run: false,
            }
        )
        .is_err()
    );
}

#[test]
fn clean_handles_more_than_1024_pipeline_directories() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let store = terminal_store(&policy, false);
    let run_root = store.root().to_path_buf();
    let project = run_root.parent().unwrap().parent().unwrap().to_path_buf();
    drop(store);
    for index in 0..1_025 {
        fs::create_dir(project.join(format!("unused-{index:04}"))).unwrap();
    }

    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();
    assert_eq!(report.failed, 0);
    assert_eq!(report.removed, 1);
    assert!(!run_root.exists());
}

#[test]
fn clean_dry_run_reports_without_deleting() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let store = terminal_store(&policy, false);
    let run_root = store.root().to_path_buf();
    drop(store);
    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: true,
        },
    )
    .unwrap();
    assert_eq!(report.removed, 0);
    assert_eq!(report.actions[0].outcome, CleanActionOutcome::WouldRemove);
    assert!(run_root.exists());
}

#[test]
fn clean_skips_run_with_active_lease() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let store = terminal_store(&policy, false);
    let run_root = store.root().to_path_buf();
    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();
    assert_eq!(report.removed, 0);
    assert!(run_root.exists());
}

#[test]
fn clean_keeps_retained_run() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let store = terminal_store(&policy, true);
    let run_root = store.root().to_path_buf();
    drop(store);
    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();
    assert_eq!(report.removed, 0);
    assert!(run_root.exists());
}

#[test]
fn clean_recovers_missing_leases_without_removing_metadata_for_a_kept_run() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let store = terminal_store(&policy, true);
    let run_root = store.root().to_path_buf();
    let pipeline = run_root.parent().unwrap().to_path_buf();
    drop(store);
    fs::remove_dir_all(pipeline.join(".leases")).unwrap();

    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();

    assert_eq!(report.failed, 0);
    assert_eq!(report.removed, 0);
    assert!(run_root.exists());
    assert!(pipeline.join(".leases").is_dir());
}

#[test]
fn clean_finishes_an_eligible_run_after_its_index_was_removed() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let store = terminal_store(&policy, false);
    let run_root = store.root().to_path_buf();
    fs::write(run_root.join("orphan-payload.bin"), b"payload").unwrap();
    let locator = store.locator().unwrap().clone();
    let index = run_root
        .parent()
        .unwrap()
        .join(".index")
        .join(format!("{}.json", locator.run_id));
    drop(store);
    fs::remove_file(index).unwrap();

    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();

    assert_eq!(report.failed, 0);
    assert_eq!(report.removed, 1);
    assert!(report.removed_logical_bytes >= 7);
    assert!(!run_root.exists());
}

#[test]
fn clean_cli_uses_policy_and_preserves_candidates_in_dry_run() {
    let temp = tempfile::tempdir().unwrap();
    for name in ["state", "exports", "locks", "tools"] {
        fs::create_dir_all(temp.path().join(name)).unwrap();
    }
    let policy = policy(temp.path());
    let store = terminal_store(&policy, false);
    let run_root = store.root().to_path_buf();
    drop(store);
    std::thread::sleep(Duration::from_millis(10));
    let path = |name: &str| temp.path().join(name).to_string_lossy().replace('\\', "/");
    let policy_file = temp.path().join("policy.yaml");
    fs::write(
        &policy_file,
        format!(
            "continuation:\n  managed_state_roots: {{ default: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 32\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n",
            path("state"), path("exports"), path("locks"), path("tools")
        ),
    )
    .unwrap();

    let output = Command::cargo_bin("v8-ci")
        .unwrap()
        .args([
            "--policy",
            policy_file.to_str().unwrap(),
            "clean",
            "--older-than",
            "1ms",
            "--dry-run",
        ])
        .output()
        .unwrap();

    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(String::from_utf8_lossy(&output.stderr).contains("WouldRemove"));
    assert!(run_root.exists());

    Command::cargo_bin("v8-ci")
        .unwrap()
        .args([
            "--policy",
            policy_file.to_str().unwrap(),
            "clean",
            "--root-id",
            "unknown",
        ])
        .assert()
        .failure()
        .code(2);
}

#[test]
fn clean_cli_includes_local_runs_without_continuation_policy() {
    let temp = tempfile::tempdir().unwrap();
    let build = temp.path().join("build");
    let mut store = RunStore::create(&build, RedactionSet::default()).unwrap();
    let run_root = store.root().to_path_buf();
    store
        .finish(v8_ci::domain::AppExitCode::Success, false)
        .unwrap();
    drop(store);
    std::thread::sleep(Duration::from_millis(10));

    let output = Command::cargo_bin("v8-ci")
        .unwrap()
        .args([
            "--config",
            temp.path().join("v8ci.yaml").to_str().unwrap(),
            "clean",
            "--older-than",
            "1ms",
            "--dry-run",
        ])
        .output()
        .unwrap();

    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(String::from_utf8_lossy(&output.stderr).contains("root=local"));
    assert!(run_root.exists());
}

#[test]
fn clean_managed_treats_a_missing_state_root_as_empty() {
    let temp = tempfile::tempdir().unwrap();
    let policy = policy(temp.path());

    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: None,
            dry_run: false,
        },
    )
    .expect("missing managed root is empty");

    assert_eq!(report.examined, 0);
    assert_eq!(report.removed, 0);
    assert_eq!(report.failed, 0);
}

#[test]
fn clean_keeps_run_with_unknown_identity_fields() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let store = terminal_store(&policy, false);
    let run_root = store.root().to_path_buf();
    let identity_path = run_root.join("identity.json");
    let mut identity: serde_json::Value =
        serde_json::from_slice(&fs::read(&identity_path).unwrap()).unwrap();
    identity["unexpected"] = serde_json::json!(true);
    fs::write(&identity_path, serde_json::to_vec(&identity).unwrap()).unwrap();
    drop(store);
    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();
    assert_eq!(report.removed, 0);
    assert_eq!(report.failed, 1);
    assert!(run_root.exists());
}

#[test]
fn clean_keeps_run_when_index_does_not_match_identity() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let store = terminal_store(&policy, false);
    let run_root = store.root().to_path_buf();
    let locator = store.locator().unwrap().clone();
    let index = run_root
        .parent()
        .unwrap()
        .join(".index")
        .join(format!("{}.json", locator.run_id));
    let mut value: serde_json::Value = serde_json::from_slice(&fs::read(&index).unwrap()).unwrap();
    value["commit_sha"] = serde_json::json!("foreign");
    fs::write(&index, serde_json::to_vec(&value).unwrap()).unwrap();
    drop(store);

    let report = RunStore::clean_managed(
        &policy,
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: Some("default".to_owned()),
            dry_run: false,
        },
    )
    .unwrap();
    assert_eq!(report.removed, 0);
    assert!(run_root.exists());
}

#[test]
fn provisional_invocation_exists_before_config_binding_and_can_enter_cleanup_pending() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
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
    let result = RunStore::bootstrap_invocation(
        &std::env::current_exe().unwrap(),
        &policy(temp.path()),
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
    let policy = policy(temp.path());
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
                ReservationIdentity::Managed {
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
    let policy = policy(temp.path());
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

#[cfg(unix)]
fn trusted_tempdir() -> tempfile::TempDir {
    use std::os::unix::fs::PermissionsExt;

    let dir = if unsafe { libc::geteuid() } == 0 {
        tempfile::tempdir_in("/root")
            .or_else(|_| tempfile::tempdir_in("/"))
            .unwrap()
    } else {
        tempfile::tempdir().unwrap()
    };
    fs::set_permissions(dir.path(), fs::Permissions::from_mode(0o755)).unwrap();
    dir
}

#[cfg(not(unix))]
fn trusted_tempdir() -> tempfile::TempDir {
    tempfile::tempdir().unwrap()
}

#[test]
fn trusted_bootstrap_records_actual_binary_identity_and_rejects_outside_root() {
    let temp = trusted_tempdir();
    let tools = temp.path().join("tools");
    fs::create_dir_all(&tools).unwrap();
    let binary = tools.join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
    fs::copy(std::env::current_exe().unwrap(), &binary).unwrap();
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(&tools, fs::Permissions::from_mode(0o755)).unwrap();
        fs::set_permissions(&binary, fs::Permissions::from_mode(0o755)).unwrap();
    }
    let digest = format!("{:x}", Sha256::digest(fs::read(&binary).unwrap()));
    let trusted = verify_trusted_binary(&binary, &policy(temp.path())).unwrap();
    assert_eq!(trusted.product, env!("CARGO_PKG_NAME"));
    assert_eq!(trusted.version.to_string(), env!("CARGO_PKG_VERSION"));
    assert_eq!(trusted.sha256, digest);

    let outside = temp.path().join(if cfg!(windows) {
        "outside.exe"
    } else {
        "outside"
    });
    fs::copy(&binary, &outside).unwrap();
    assert!(verify_trusted_binary(&outside, &policy(temp.path())).is_err());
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
    let status = Command::new("icacls")
        .arg(&binary)
        .args(["/grant", "*S-1-1-0:(F)"])
        .status()
        .unwrap();
    assert!(status.success());
    assert!(verify_trusted_binary(&binary, &policy(temp.path())).is_err());
}

#[cfg(unix)]
#[test]
fn trusted_bootstrap_rejects_writable_or_symlinked_binary() {
    use std::os::unix::fs::{PermissionsExt, symlink};

    let temp = trusted_tempdir();
    let tools = temp.path().join("tools");
    fs::create_dir_all(&tools).unwrap();
    fs::set_permissions(&tools, fs::Permissions::from_mode(0o755)).unwrap();
    let binary = tools.join("v8-ci");
    fs::copy(std::env::current_exe().unwrap(), &binary).unwrap();
    fs::set_permissions(&binary, fs::Permissions::from_mode(0o777)).unwrap();
    assert!(verify_trusted_binary(&binary, &policy(temp.path())).is_err());

    fs::set_permissions(&binary, fs::Permissions::from_mode(0o700)).unwrap();
    let link = tools.join("linked-v8-ci");
    symlink(&binary, &link).unwrap();
    assert!(verify_trusted_binary(&link, &policy(temp.path())).is_err());
}

#[cfg(unix)]
#[test]
fn trusted_bootstrap_rejects_writable_parent_directory() {
    use std::os::unix::fs::PermissionsExt;
    use v8_ci::continuation::TrustedBinaryError;

    let temp = trusted_tempdir();
    let tools = temp.path().join("tools");
    fs::create_dir_all(&tools).unwrap();
    let binary = tools.join("v8-ci");
    fs::copy(std::env::current_exe().unwrap(), &binary).unwrap();
    fs::set_permissions(&binary, fs::Permissions::from_mode(0o755)).unwrap();
    fs::set_permissions(&tools, fs::Permissions::from_mode(0o755)).unwrap();
    assert!(verify_trusted_binary(&binary, &policy(temp.path())).is_ok());

    for mode in [0o775, 0o777] {
        fs::set_permissions(&tools, fs::Permissions::from_mode(mode)).unwrap();
        let err = verify_trusted_binary(&binary, &policy(temp.path())).unwrap_err();
        assert!(
            matches!(err, TrustedBinaryError::InsecureOwnershipOrMode),
            "unexpected error for mode {mode:#o}: {err:?}"
        );
    }

    fs::set_permissions(&tools, fs::Permissions::from_mode(0o755)).unwrap();
}
#[test]
fn exact_clean_managed_removes_only_selected_fresh_terminal_run() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let target = terminal_store(&policy, false);
    let path = target.root().to_owned();
    let id = target.locator().unwrap().run_id.clone();
    drop(target);
    let other = terminal_store(&policy, false);
    let other_path = other.root().to_owned();
    drop(other);
    let corrupt = path
        .parent()
        .unwrap()
        .join(uuid::Uuid::new_v4().to_string());
    fs::create_dir(&corrupt).unwrap();
    fs::write(corrupt.join("run.json"), b"broken").unwrap();
    let mut options = CleanOptions {
        run_id: Some(id.clone()),
        root_id: Some("default".into()),
        completed_before_unix_ms: 0,
        dry_run: true,
    };
    let report = RunStore::clean_managed(&policy, &options).unwrap();
    assert_eq!(report.failed, 0);
    assert_eq!(report.examined, 1);
    assert_eq!(report.actions[0].run_id, id);
    assert_eq!(report.actions[0].outcome, CleanActionOutcome::WouldRemove);
    assert!(path.exists());
    options.dry_run = false;
    let report = RunStore::clean_managed(&policy, &options).unwrap();
    assert_eq!(report.removed, 1);
    assert!(!path.exists());
    assert!(other_path.exists());
    assert!(corrupt.exists());
}

#[test]
fn exact_clean_managed_never_removes_abandoned_nonterminal_run() {
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    let policy = policy(temp.path());
    let store = RunStore::create_invocation(
        &policy,
        "default",
        &context(),
        executable_identity(),
        RedactionSet::default(),
    )
    .unwrap();
    let path = store.root().to_owned();
    let id = store.locator().unwrap().run_id.clone();
    drop(store);
    let options = CleanOptions {
        run_id: Some(id),
        root_id: Some("default".into()),
        completed_before_unix_ms: u128::MAX,
        dry_run: false,
    };
    let report = RunStore::clean_managed(&policy, &options).unwrap();
    assert_eq!(report.failed, 0);
    assert_eq!(report.skipped, 1);
    assert!(path.exists());
}
#[test]
fn exact_clean_root_named_local_selects_managed_history() {
    let temp = tempfile::tempdir().unwrap();
    for name in ["state", "locks", "exports", "tools"] {
        fs::create_dir_all(temp.path().join(name)).unwrap();
    }
    let policy = policy(temp.path());
    let store = terminal_store(&policy, false);
    let run_path = store.root().to_owned();
    let id = store.locator().unwrap().run_id.clone();
    drop(store);
    let local_path = temp.path().join("build/v8-ci").join(&id);
    fs::create_dir_all(&local_path).unwrap();
    fs::write(local_path.join("run.json"), b"broken").unwrap();
    let path = |name: &str| temp.path().join(name).to_string_lossy().replace('\\', "/");
    let policy_file = temp.path().join("policy.yaml");
    fs::write(&policy_file, format!("continuation:\n  managed_state_roots: {{ local: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 32\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n", path("state"), path("exports"), path("locks"), path("tools"))).unwrap();
    let output = Command::cargo_bin("v8-ci")
        .unwrap()
        .current_dir(temp.path())
        .args([
            "--policy",
            policy_file.to_str().unwrap(),
            "clean",
            "--run-id",
            &id,
            "--root-id",
            "local",
            "--json",
        ])
        .output()
        .unwrap();
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let report: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(report["roots"][0]["kind"], "managed");
    assert_eq!(report["actions"][0]["run_id"], id);
    assert!(!run_path.exists());
    assert!(local_path.exists());
}

#[test]
fn local_server_resource_record_preserves_managed_mutation_lock() {
    use v8_ci::infobase::lock::{self, DatabaseLockKey, LockOwner};
    let temp = tempfile::tempdir().unwrap();
    fs::create_dir_all(temp.path().join("state")).unwrap();
    fs::create_dir_all(temp.path().join("locks")).unwrap();
    let policy = policy(temp.path());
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
    let resource = ReservationResource::Server {
        cluster_id: "cluster".into(),
        reference: "prepare".into(),
    };
    let database_key = DatabaseLockKey::new("host:1545", "prepare").unwrap();
    let lease = lock::acquire(
        &policy.durable_lock_root,
        &database_key,
        &LockOwner {
            run_id: "previous".into(),
            host: "runner".into(),
        },
        std::time::Duration::from_secs(1),
    )
    .unwrap();
    drop(lease);
    let metadata_path = policy
        .durable_lock_root
        .join(format!("{}.owner.json", database_key.file_name()));
    let metadata = fs::read(&metadata_path).unwrap();
    store.claim_reservation("server", resource.clone()).unwrap();

    store
        .record_server_resources(std::slice::from_ref(&resource))
        .unwrap();
    let registry = ReservationStore::open(&policy.durable_lock_root).unwrap();
    let identity = ReservationIdentity::Managed { run: owner };
    assert!(
        registry
            .continue_owner(&resource, &identity, "server")
            .is_ok()
    );
    store.begin_reservation_mutation("prepare").unwrap();
    assert!(
        registry
            .continue_owner(&resource, &identity, "server")
            .is_err()
    );
    store.complete_reservation_mutation().unwrap();
    store.verify_reservation().unwrap();
    assert!(
        registry
            .continue_owner(&resource, &identity, "server")
            .is_ok()
    );
    store.release_reservation().unwrap();
    assert!(
        registry
            .continue_owner(&resource, &identity, "server")
            .is_err()
    );
    assert_eq!(fs::read(metadata_path).unwrap(), metadata);
}
