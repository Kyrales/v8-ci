use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, BTreeSet};
use std::env;
use std::fs;
use std::path::{Path, PathBuf};
#[cfg(windows)]
use std::process::Command;

use tempfile::tempdir;

#[test]
fn pending_sonar_cleanup_can_reopen_but_running_sonar_run_cannot() {
    for finish in [false, true] {
        let temp = tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let id = store
            .root()
            .file_name()
            .unwrap()
            .to_str()
            .unwrap()
            .to_owned();
        let resources = serde_json::json!({
            "schema":1,"context":"desktop-linux","endpoint":"npipe:////./pipe/dockerDesktopLinuxEngine",
            "image_id":"sha256:scanner","nonce":"7d3ee3c6-fe48-4929-bf86-3841927d2d3d",
            "containers":[],"volumes":["v8-ci-sonar-7d3ee3c6-fe48-4929-bf86-3841927d2d3d-work"],
            "cache":null,"phase":"attempt-1","cleanup":"uncertain"
        });
        fs::write(
            store.root().join("sonar-resources.json"),
            serde_json::to_vec(&resources).unwrap(),
        )
        .unwrap();
        if finish {
            store
                .finish_with_retention(AppExitCode::Infra, false)
                .unwrap();
            assert_eq!(store.lifecycle_name(), "cleanup-pending");
        }
        drop(store);
        let reopened = RunStore::open_local_workspace(temp.path(), &id);
        assert_eq!(
            reopened.is_ok(),
            finish,
            "cleanup must open only a non-running Sonar run"
        );
        if let Ok(store) = reopened {
            assert_eq!(store.lifecycle_name(), "cleanup-pending");
        }
    }
}

#[test]
fn cleaned_sonar_resources_allow_cli_to_finish_pending_local_cleanup() {
    let temp = tempdir().unwrap();
    let build = temp.path().join("build");
    let mut store = RunStore::create(&build, RedactionSet::default()).unwrap();
    let run = store.root().to_owned();
    let id = run.file_name().unwrap().to_str().unwrap().to_owned();
    let mut resources = serde_json::json!({
        "schema":1,"context":"desktop-linux","endpoint":"npipe:////./pipe/dockerDesktopLinuxEngine",
        "image_id":"sha256:scanner","nonce":"7d3ee3c6-fe48-4929-bf86-3841927d2d3d",
        "containers":[],"volumes":[],"cache":null,"phase":"attempt-1","cleanup":"uncertain"
    });
    fs::write(
        run.join("sonar-resources.json"),
        serde_json::to_vec(&resources).unwrap(),
    )
    .unwrap();
    store
        .finish_with_retention(AppExitCode::Infra, false)
        .unwrap();
    drop(store);
    // Simulate the real boundary: Docker cleanup succeeded, but run finalization did not.
    resources["cleanup"] = "clean".into();
    resources["phase"] = "finished".into();
    fs::write(
        run.join("sonar-resources.json"),
        serde_json::to_vec(&resources).unwrap(),
    )
    .unwrap();
    let policy = temp.path().join("policy.json");
    fs::write(&policy, "{}").unwrap();
    let output = std::process::Command::new(env!("CARGO_BIN_EXE_v8-ci"))
        .arg("--config")
        .arg(temp.path().join("v8ci.yaml"))
        .arg("--policy")
        .arg(policy)
        .args(["cleanup", "--local", "--run-id", &id])
        .output()
        .unwrap();
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).unwrap()).unwrap();
    assert_eq!(
        record["lifecycle"]["phase"],
        "terminal",
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert_eq!(record["lifecycle"]["retained"], false);
    assert_eq!(record["lifecycle"]["exit"], "infra");
    assert_eq!(
        output.status.code(),
        Some(3),
        "cleanup preserves the original run result"
    );
}

#[test]
fn unselected_cleanup_retains_payload_for_every_exit_and_recovery() {
    use v8_ci::domain::StageSelection;
    for exit in [
        AppExitCode::Success,
        AppExitCode::Test,
        AppExitCode::Infra,
        AppExitCode::Cancelled,
    ] {
        let temp = tempdir().unwrap();
        let full = Planner::build(&resolved_config(), "ci").unwrap();
        let plan = Planner::select(
            &full,
            &StageSelection {
                ids: [StepId::new("v8.prepare")].into_iter().collect(),
            },
        )
        .unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        store.write_plan(&plan).unwrap();
        let payload = store.root().join("prepared/prepared.dt");
        write_file(&payload, b"retain me");
        store
            .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
            .unwrap();
        store.finish_with_retention(exit, false).unwrap();
        assert_eq!(fs::read(&payload).unwrap(), b"retain me");
        let record = run_json(&store);
        assert_eq!(record["cleanup_intent"], "not-selected");
        assert_eq!(
            record["selection"]["ids"],
            serde_json::json!(["v8.prepare"])
        );
        drop(store);
        RunStore::reconcile(temp.path()).unwrap();
        assert_eq!(fs::read(&payload).unwrap(), b"retain me");
    }
    let temp = tempdir().unwrap();
    let full = Planner::build(&resolved_config(), "ci").unwrap();
    let plan = Planner::select(
        &full,
        &StageSelection {
            ids: [StepId::new("v8.prepare")].into_iter().collect(),
        },
    )
    .unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store.write_plan(&plan).unwrap();
    let payload = store.root().join("prepared/prepared.dt");
    write_file(&payload, b"abandoned");
    store
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .unwrap();
    let run = store.root().to_owned();
    drop(store);
    RunStore::reconcile(temp.path()).unwrap();
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["lifecycle"]["phase"], "terminal");
    assert_eq!(record["lifecycle"]["retained"], true);
    assert_eq!(fs::read(payload).unwrap(), b"abandoned");
}

#[test]
fn recovery_of_terminalizing_server_run_keeps_manual_cleanup_available() {
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store
        .record_server_resources(&[v8_ci::continuation::ReservationResource::Server {
            cluster_id: "cluster".into(),
            reference: "va".into(),
        }])
        .unwrap();
    let root = store.root().to_path_buf();
    let mut record = run_json(&store);
    drop(store);
    record["lifecycle"] =
        serde_json::json!({ "phase": "terminalizing", "requested": "success", "retain": false });
    fs::write(root.join("run.json"), serde_json::to_vec(&record).unwrap()).unwrap();
    RunStore::reconcile(temp.path()).unwrap();
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(root.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["lifecycle"]["retained"], true);
    let store =
        RunStore::open_local_workspace(temp.path(), root.file_name().unwrap().to_str().unwrap())
            .unwrap();
    store.verify_server_resources().unwrap();
}

#[test]
fn server_ownership_is_not_released_while_a_consumer_is_uncertain() {
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store
        .record_server_resources(&[v8_ci::continuation::ReservationResource::Server {
            cluster_id: "cluster".into(),
            reference: "va".into(),
        }])
        .unwrap();
    let marker = store.root().join("staging/cf/v8.test.va.1/barrier.cf");
    store
        .begin_group_server_barrier("v8.test.va.1", "Srvr=host;Ref=va", &marker)
        .unwrap();
    assert!(store.release_server_resources().is_err());
    store.verify_server_resources().unwrap();
}

#[test]
fn server_resources_without_registry_survive_retention_and_cleanup() {
    use v8_ci::{
        config::RedactionSet, continuation::ReservationResource, domain::AppExitCode,
        run_store::RunStore,
    };
    let temp = tempdir().unwrap();
    let resources = [
        ReservationResource::Server {
            cluster_id: "cluster-a".into(),
            reference: "prepare".into(),
        },
        ReservationResource::Server {
            cluster_id: "cluster-a".into(),
            reference: "va_second".into(),
        },
    ];
    let build = temp.path().join("project-a");
    let mut first = RunStore::create(&build, RedactionSet::default()).unwrap();
    first.record_server_resources(&resources).unwrap();
    assert_eq!(run_json(&first)["server_resources"]["version"], 2);
    first
        .finish_with_retention(AppExitCode::Success, true)
        .unwrap();
    let id = first
        .root()
        .file_name()
        .unwrap()
        .to_str()
        .unwrap()
        .to_owned();
    drop(first);
    let mut second =
        RunStore::create(&temp.path().join("project-b"), RedactionSet::default()).unwrap();
    assert!(second.record_server_resources(&resources[1..]).is_ok());
    let mut first = RunStore::open_local_workspace(&build, &id).unwrap();
    first.verify_server_resources().unwrap();
    first.cleanup_retained_run().unwrap();
    second.record_server_resources(&resources).unwrap();
}

#[test]
fn prepared_dump_locator_requires_registration_and_matching_artifact_hash() {
    let temp = tempdir().unwrap();
    let mut store =
        v8_ci::run_store::RunStore::create(temp.path(), v8_ci::config::RedactionSet::default())
            .unwrap();
    assert!(store.prepared_dump_payload().unwrap().is_none());
    let staged = store.root().join("staging/dump.dt");
    fs::create_dir_all(staged.parent().unwrap()).unwrap();
    fs::write(&staged, b"prepared dump").unwrap();
    store
        .publish_artifact(
            &staged,
            &v8_ci::run_store::ArtifactDestination::new("prepared/prepared.dt").unwrap(),
        )
        .unwrap();
    assert!(store.prepared_dump_payload().unwrap().is_none());
    let path = store.root().join("prepared/prepared.dt");
    store
        .register_infobase(v8_ci::run_store::DatabasePayloadKind::PreparedDump, &path)
        .unwrap();
    assert_eq!(store.prepared_dump_payload().unwrap().unwrap(), path);
    fs::write(path, b"tampered dump").unwrap();
    assert!(store.prepared_dump_payload().is_err());
}

#[test]
fn syntax_exception_input_is_private_frozen_and_rechecked() {
    let temp = tempdir().unwrap();
    let mut store =
        v8_ci::run_store::RunStore::create(temp.path(), v8_ci::config::RedactionSet::default())
            .unwrap();
    let path = store.freeze_syntax_exceptions(b"known message\n").unwrap();
    assert_eq!(fs::read(&path).unwrap(), b"known message\n");
    assert_eq!(
        store.freeze_syntax_exceptions(b"known message\n").unwrap(),
        path
    );
    assert!(store.freeze_syntax_exceptions(b"different\n").is_err());
    fs::write(&path, b"tampered\n").unwrap();
    assert!(store.freeze_syntax_exceptions(b"known message\n").is_err());
    assert!(store.artifact_metadata_with_prefix("inputs/").is_empty());
}
use v8_ci::domain::{
    AppExitCode, ExecutablePlanSnapshotV1, ReasonCode, StateReason, StepId, StepState,
    aggregate_exit,
};

use v8_ci::run_store::{
    ArtifactDestination, CleanActionOutcome, CleanOptions, DatabasePayloadKind,
    ExternalPublicationIntent, RunLease, RunStore, RunStoreError, StageLogLifecycle,
};

#[test]
fn stage_logs_are_registered_collision_safe_and_selected_in_plan_order() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");

    let first = store
        .begin_stage_log(&StepId::new("v8.prepare"), 0)
        .expect("first log");
    let second = store
        .begin_stage_log(&StepId::new("v8.test.yaxunit"), 1)
        .expect("second log");
    assert_eq!(first.relative_path, "v8_prepare.log");
    assert_eq!(second.relative_path, "v8_test_yaxunit.log");
    assert_ne!(first.relative_path, second.relative_path);
    assert_eq!(first.lifecycle, StageLogLifecycle::Opening);
    assert!(store.begin_stage_log(&StepId::new("foreign"), 3).is_err());
    assert!(
        store
            .begin_stage_log(&StepId::new("v8.test.yaxunit"), 7)
            .is_err()
    );

    store
        .activate_stage_log(&StepId::new("v8.prepare"))
        .unwrap();
    assert!(run_json(&store)["stage_logs"]["v8.prepare"]["started_unix_ms"].is_null());
    store
        .activate_stage_log(&StepId::new("v8.prepare"))
        .unwrap();
    store
        .transition(&StepId::new("v8.prepare"), StepState::Ready)
        .unwrap();
    store
        .transition(&StepId::new("v8.prepare"), StepState::Running)
        .unwrap();
    let started = run_json(&store)["stage_logs"]["v8.prepare"]["started_unix_ms"]
        .as_u64()
        .expect("stage start persisted");
    assert!(started > 0);
    assert!(run_json(&store)["stage_logs"]["v8.test.yaxunit"]["started_unix_ms"].is_null());
    store
        .prepare_stage_log_terminal(&StepId::new("v8.prepare"), StepState::Succeeded)
        .unwrap();
    store
        .complete_stage_log(&StepId::new("v8.prepare"))
        .unwrap();
    assert!(
        run_json(&store)["stage_logs"]["v8.prepare"]["finished_unix_ms"]
            .as_u64()
            .unwrap()
            >= started
    );
    store
        .transition(&StepId::new("v8.prepare"), StepState::Succeeded)
        .unwrap();
    store
        .clear_stage_log_terminal(&StepId::new("v8.prepare"))
        .unwrap();

    let logs = store
        .completed_stage_logs_before(&StepId::new("v8.test.yaxunit"))
        .unwrap();
    assert_eq!(logs.len(), 1);
    assert_eq!(logs[0].step_id, "v8.prepare");
}

#[test]
fn stage_log_recovery_creates_opening_file_and_finishes_terminal_active_log() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");
    store
        .begin_stage_log(&StepId::new("v8.prepare"), 0)
        .unwrap();

    store.reconcile_stage_logs().expect("activate opening log");
    assert!(store.root().join("v8_prepare.log").is_file());
    store
        .transition(&StepId::new("v8.prepare"), StepState::Ready)
        .unwrap();
    store
        .transition(&StepId::new("v8.prepare"), StepState::Running)
        .unwrap();
    store
        .transition(&StepId::new("v8.prepare"), StepState::Succeeded)
        .unwrap();

    store
        .reconcile_stage_logs()
        .expect("complete terminal active log");
    let json = run_json(&store);
    assert_eq!(json["stage_logs"]["v8.prepare"]["lifecycle"], "completed");
    assert!(json["stage_logs"]["v8.prepare"]["pending_terminal_state"].is_null());
}

#[test]
fn stage_log_recovery_applies_durable_outcome_without_rerunning_step() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");
    let step = StepId::new("v8.prepare");
    store.begin_stage_log(&step, 0).unwrap();
    store.activate_stage_log(&step).unwrap();
    store.transition(&step, StepState::Ready).unwrap();
    store.transition(&step, StepState::Running).unwrap();
    store
        .prepare_stage_log_terminal(&step, StepState::Succeeded)
        .unwrap();
    store.complete_stage_log(&step).unwrap();

    store.reconcile_stage_logs().expect("recover outcome");

    assert_eq!(store.state_snapshot()[&step], StepState::Succeeded);
    assert!(run_json(&store)["stage_logs"]["v8.prepare"]["pending_terminal_state"].is_null());
}

#[test]
fn stage_log_recovery_applies_pending_outcome_from_active_log() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");
    let step = StepId::new("v8.prepare");
    store.begin_stage_log(&step, 0).unwrap();
    store.activate_stage_log(&step).unwrap();
    store.transition(&step, StepState::Ready).unwrap();
    store.transition(&step, StepState::Running).unwrap();
    store
        .prepare_stage_log_terminal(&step, StepState::Succeeded)
        .unwrap();

    store
        .reconcile_stage_logs()
        .expect("recover active outcome");

    assert_eq!(store.state_snapshot()[&step], StepState::Succeeded);
    assert_eq!(
        run_json(&store)["stage_logs"]["v8.prepare"]["lifecycle"],
        "completed"
    );
    let log = fs::read_to_string(store.root().join("v8_prepare.log")).unwrap();
    assert!(log.contains("[ВОССТАНОВЛЕНИЕ]"));
    assert!(log.contains("[ЭТАП] Завершён после восстановления"));
}

#[test]
fn stage_log_recovery_applies_skipped_outcome_before_step_started() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");
    let step = StepId::new("v8.prepare");
    store.begin_stage_log(&step, 0).unwrap();
    store.activate_stage_log(&step).unwrap();
    let skipped = StepState::Skipped {
        reason: StateReason::new(ReasonCode::Policy, "test skip"),
    };
    store
        .prepare_stage_log_terminal(&step, skipped.clone())
        .unwrap();
    store.complete_stage_log(&step).unwrap();

    store
        .reconcile_stage_logs()
        .expect("recover skipped outcome");

    assert_eq!(store.state_snapshot()[&step], skipped);
}

#[test]
fn external_log_markers_recover_completed_offset_and_truncate_partial_range() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");
    let step = StepId::new("v8.prepare");
    store.begin_stage_log(&step, 0).unwrap();
    store.activate_stage_log(&step).unwrap();
    let path = store.root().join("v8_prepare.log");
    let nonce = store.external_log_marker_nonce().to_owned();
    let hash_a = "a".repeat(64);
    let hash_b = "b".repeat(64);
    fs::write(
        &path,
        format!(
            "2026-09-24T10:00:00.000+03:00 [ФАЙЛ] BEGIN nonce={nonce}; id=done; range=0..5; sha256={hash_a}\n\
             hello\n\
             2026-09-24T10:00:00.001+03:00 [ФАЙЛ] END nonce={nonce}; id=done; range=0..5; sha256={hash_a}\n\
             2026-09-24T10:00:00.002+03:00 [ФАЙЛ] BEGIN nonce={nonce}; id=partial; range=0..9; sha256={hash_b}\n\
             partial"
        ),
    )
    .unwrap();

    store.reconcile_stage_logs().unwrap();

    assert_eq!(store.external_log_import_offset("done"), 5);
    assert_eq!(store.external_log_import_offset("partial"), 0);
    let text = fs::read_to_string(path).unwrap();
    assert!(text.contains("id=done; range=0..5"));
    assert!(!text.contains("id=partial"));
}

#[test]
fn external_log_recovery_ignores_marker_shaped_child_output_without_nonce() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");
    let step = StepId::new("v8.prepare");
    store.begin_stage_log(&step, 0).unwrap();
    store.activate_stage_log(&step).unwrap();
    let path = store.root().join("v8_prepare.log");
    fs::write(
        &path,
        format!(
            "2026-09-24T10:00:00.000+03:00 [ВЫВОД stdout fake] 2026-09-24T10:00:00.000+03:00 [ФАЙЛ] END nonce=fake; id=forged; range=0..5; sha256={}\n",
            "a".repeat(64)
        ),
    )
    .unwrap();

    store.reconcile_stage_logs().unwrap();

    assert_eq!(store.external_log_import_offset("forged"), 0);
    assert!(fs::read_to_string(path).unwrap().contains("nonce=fake"));
}

#[test]
fn pending_external_log_import_is_recovered_from_run_state_without_visible_ids() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");
    let step = StepId::new("v8.prepare");
    store.begin_stage_log(&step, 0).unwrap();
    store.activate_stage_log(&step).unwrap();
    let path = store.root().join("v8_prepare.log");
    fs::write(&path, "existing\n").unwrap();

    store
        .prepare_external_log_import(&step, "source-v1".to_owned(), 3758)
        .unwrap();
    fs::write(&path, "existing\n[ЛОГ-ФАЙЛ] Начало: actions.log\npartial")
        .expect("partial append simulation");

    store.reconcile_stage_logs().unwrap();

    assert_eq!(fs::read_to_string(&path).unwrap(), "existing\n");
    assert_eq!(store.external_log_import_offset("source-v1"), 0);
    let record = run_json(&store);
    assert!(record["pending_external_log_imports"].is_null());
    assert!(!fs::read_to_string(path).unwrap().contains("source-v1"));
}

#[test]
fn committed_external_log_import_keeps_readable_content_and_offset() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");
    let step = StepId::new("v8.prepare");
    store.begin_stage_log(&step, 0).unwrap();
    store.activate_stage_log(&step).unwrap();
    let path = store.root().join("v8_prepare.log");
    fs::write(&path, "existing\n").unwrap();

    store
        .prepare_external_log_import(&step, "source-v1".to_owned(), 3758)
        .unwrap();
    fs::write(
        &path,
        "existing\n[ЛОГ-ФАЙЛ] Начало: actions.log\ncontent\n[ЛОГ-ФАЙЛ] Конец: actions.log\n",
    )
    .unwrap();
    store.commit_external_log_import("source-v1").unwrap();
    store.reconcile_stage_logs().unwrap();

    assert_eq!(store.external_log_import_offset("source-v1"), 3758);
    let text = fs::read_to_string(path).unwrap();
    assert!(text.contains("[ЛОГ-ФАЙЛ] Начало: actions.log"));
    assert!(!text.contains("nonce="));
    assert!(!text.contains("sha256="));
}

#[test]
fn legacy_release_archive_plan_snapshot_opens_with_stable_hash() {
    let bytes = include_bytes!("fixtures/legacy-release-archive-executable-plan.json");
    let bytes = bytes.strip_suffix(b"\n").unwrap_or(bytes);
    assert_eq!(
        format!("{:x}", Sha256::digest(bytes)),
        "180cbf2003c5deb32c1a563b99813552b40abfc181feed1cc055e1541b4b1ce1"
    );
    let snapshot = ExecutablePlanSnapshotV1::decode_strict(bytes).expect("legacy schema-v1");
    assert_eq!(serde_json::to_vec(&snapshot).unwrap(), bytes);
    let plan = snapshot
        .into_plan()
        .expect("legacy dependency remains valid");
    assert_eq!(plan.nodes().len(), 2);
}

#[test]
fn external_publication_intent_is_durable_and_exactly_idempotent() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let intent = ExternalPublicationIntent {
        provider: "gitflic".into(),
        operation_id: "snapshot-0123456789ab".into(),
        request_sha256: "a".repeat(64),
    };
    store.begin_external_publication(intent.clone()).unwrap();
    store.begin_external_publication(intent.clone()).unwrap();
    assert_eq!(store.external_publication(), Some(&intent));
    assert!(
        store
            .begin_external_publication(ExternalPublicationIntent {
                operation_id: "snapshot-foreign".into(),
                ..intent
            })
            .is_err()
    );
    let json = run_json(&store);
    assert_eq!(json["external_publication"]["provider"], "gitflic");
    store.clear_external_publication().unwrap();
    assert!(store.external_publication().is_none());
}

#[test]
fn notification_delivery_checkpoints_each_batch_durably() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    store
        .begin_notification_intent(ExternalPublicationIntent {
            provider: "telegram".into(),
            operation_id: "run".into(),
            request_sha256: "a".repeat(64),
        })
        .unwrap();
    assert_eq!(store.notification_delivery_checkpoint(), (0, None));
    store.mark_notification_batch_in_flight(0).unwrap();
    assert_eq!(store.notification_delivery_checkpoint(), (0, Some(0)));
    store.acknowledge_notification_batch(0).unwrap();
    assert_eq!(store.notification_delivery_checkpoint(), (1, None));
    store.mark_notification_batch_in_flight(1).unwrap();
    store.reject_notification_batch(1).unwrap();
    assert_eq!(store.notification_delivery_checkpoint(), (1, None));
}

#[test]
fn notification_delivery_reuses_immutable_message_and_manifest_on_resume() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let initial = store
        .prepare_notification_delivery(
            ExternalPublicationIntent {
                provider: "telegram".into(),
                operation_id: "run".into(),
                request_sha256: "a".repeat(64),
            },
            "original message".into(),
            vec!["diagnostics.zip:10:hash".into()],
        )
        .unwrap();
    assert_eq!(initial, "original message");
    let resumed = store
        .prepare_notification_delivery(
            ExternalPublicationIntent {
                provider: "telegram".into(),
                operation_id: "run".into(),
                request_sha256: "b".repeat(64),
            },
            "changed duration".into(),
            vec!["diagnostics.zip:10:hash".into()],
        )
        .unwrap();
    assert_eq!(resumed, "original message");
}

#[test]
fn cumulative_outcome_is_monotonic_across_segments() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    assert_eq!(
        store.record_cumulative_outcome(AppExitCode::Test).unwrap(),
        AppExitCode::Test
    );
    assert_eq!(
        store
            .record_cumulative_outcome(AppExitCode::Success)
            .unwrap(),
        AppExitCode::Test
    );
    assert_eq!(
        store.record_cumulative_outcome(AppExitCode::Infra).unwrap(),
        AppExitCode::Infra
    );
    assert_eq!(store.cumulative_outcome(), AppExitCode::Infra);
    assert_eq!(run_json(&store)["cumulative_exit"], "infra");
}

#[test]
fn cleanup_refuses_to_bypass_a_pending_server_session_barrier() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let destination = store.root().join("staging/cf/server.cf");
    store
        .begin_server_barrier("Srvr=host;Ref=ci_prepare", &destination)
        .unwrap();

    assert!(store.cleanup_infobases().is_err());
}
use v8_ci::{
    config::{
        EnvError, EnvSource, ExecSpec, PipelineConfig, RedactionSet, SecretString, Selection,
        StepKind, StepSpec, load_config, resolve_config,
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
                reason: StateReason::new(ReasonCode::Cancelled, "signal"),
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
                    reason: StateReason::new(ReasonCode::Dependency, "dependency"),
                }
            ]
        ),
        AppExitCode::Success
    );
    assert_eq!(
        aggregate_exit(false, &[StepState::Running]),
        AppExitCode::Infra
    );
}

#[test]
fn skipped_and_cancelled_reasons_survive_json_round_trip() {
    for state in [
        StepState::Skipped {
            reason: StateReason::new(ReasonCode::Dependency, "prepare failed"),
        },
        StepState::Cancelled {
            reason: StateReason::new(ReasonCode::Cancelled, "ctrl-c"),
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
    let mut store = create_store(temp.path()).expect("create store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");
    let _: &RunLease = store.lease();
    let mut versions = Vec::new();
    for state in [StepState::Ready, StepState::Running, StepState::Succeeded] {
        store
            .transition(&StepId::new("v8.prepare"), state)
            .expect("transition");
        versions.push(run_json(&store)["version"].as_u64().expect("version"));
    }
    assert!(versions.windows(2).all(|pair| pair[0] < pair[1]));
    assert!(
        !fs::read_dir(store.root())
            .expect("run directory")
            .filter_map(Result::ok)
            .any(|entry| entry.file_name().to_string_lossy().ends_with(".tmp"))
    );
}

#[test]
fn notification_steps_follow_pipeline_ordinals_instead_of_step_ids() {
    let temp = tempdir().expect("temp dir");
    let mut config = resolved_config();
    config.version = 2;
    let ordered = [
        StepKind::Prepare,
        StepKind::Yaxunit,
        StepKind::Va,
        StepKind::ReportPublish,
        StepKind::MakeCf,
        StepKind::ReleasePublish,
        StepKind::NotifySend,
        StepKind::Cleanup,
    ];
    config.pipelines.insert(
        "ci".to_owned(),
        PipelineConfig {
            execution_mode: Default::default(),
            steps: ordered
                .into_iter()
                .map(|step| StepSpec::BuiltIn {
                    needs: None,
                    va_selection: None,
                    extensions: None,
                    step,
                    timeout: None,
                    retry: 0,
                })
                .collect(),
        },
    );
    let plan = Planner::build(&config, "ci").expect("plan");
    let mut store = create_store(temp.path()).expect("store");
    store.write_plan(&plan).expect("write plan");
    for step in ordered[..6].iter().copied() {
        let id = StepId::new(step.identity());
        for state in [StepState::Ready, StepState::Running, StepState::Succeeded] {
            store.transition(&id, state).expect("transition");
        }
    }

    let ids = store
        .notification_steps()
        .expect("notification steps")
        .into_iter()
        .map(|(id, ..)| id)
        .collect::<Vec<_>>();

    assert_eq!(
        ids,
        [
            "v8.prepare",
            "v8.test.yaxunit",
            "v8.test.va",
            "report.publish",
            "v8.make.cf",
            "release.publish",
        ]
    );
}

#[test]
fn journal_recovery_requeues_only_the_interrupted_running_step() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("create store");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    store.write_plan(&plan).expect("write plan");
    let prepare = StepId::new("v8.prepare");
    store.transition(&prepare, StepState::Ready).unwrap();
    store.transition(&prepare, StepState::Running).unwrap();

    assert_eq!(
        store.recover_interrupted_steps().unwrap(),
        vec![prepare.clone()]
    );
    assert_eq!(store.state_snapshot()[&prepare], StepState::Ready);
    assert!(store.recover_interrupted_steps().unwrap().is_empty());
}

#[cfg(windows)]
#[test]
#[ignore = "Windows replacement diagnostic; preserves temporary evidence on failure"]
fn repeated_run_updates_preserve_failure_evidence() {
    let temp = tempdir().unwrap();
    let mut store = create_store(temp.path()).unwrap();
    for iteration in 0..16384 {
        if let Err(error) = store.record_cumulative_outcome(AppExitCode::Success) {
            let run_root = store.root().to_owned();
            let evidence_root = temp.keep();
            panic!(
                "iteration={iteration}; evidence={}; run={}; error={error}",
                evidence_root.display(),
                run_root.display()
            );
        }
    }
}

#[test]
fn staged_publication_atomically_replaces_existing_artifact() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("create store");
    let target = store.root().join("prepared/prepared.dt");
    write_file(&target, b"old");
    let stage = store.root().join("staging/new.dt");
    write_file(&stage, b"new artifact");

    let metadata = store
        .publish_artifact(&stage, &destination("prepared/prepared.dt"))
        .expect("publish replacement");
    assert_eq!(fs::read(&target).expect("new artifact"), b"new artifact");
    assert_eq!(metadata.size, 12);
    assert_eq!(metadata.sha256.len(), 64);
    assert!(!stage.exists());
}

#[test]
fn publication_rejects_source_and_target_escape() {
    let temp = tempdir().expect("temp dir");
    let outside = temp.path().join("outside.dt");
    fs::write(&outside, b"outside").expect("outside stage");
    let mut store = create_store(&temp.path().join("build")).expect("create store");
    let inside = store.root().join("staging/inside.dt");
    fs::create_dir_all(inside.parent().expect("staging parent")).expect("staging");
    fs::write(&inside, b"inside").expect("inside stage");

    assert!(matches!(
        store.publish_artifact(&outside, &destination("prepared/prepared.dt")),
        Err(RunStoreError::PathEscape { .. })
    ));
    assert!(matches!(
        ArtifactDestination::new("../escaped.dt"),
        Err(RunStoreError::PathEscape { .. })
    ));
    assert!(ArtifactDestination::new(".lease").is_err());
}

#[cfg(windows)]
#[test]
fn create_rejects_managed_root_junction() {
    let temp = tempdir().expect("temp dir");
    let build = temp.path().join("build");
    let outside = temp.path().join("outside");
    fs::create_dir_all(&build).expect("build dir");
    fs::create_dir(&outside).expect("outside dir");
    let status = Command::new("cmd")
        .args(["/c", "mklink", "/J"])
        .arg(build.join("v8-ci"))
        .arg(&outside)
        .status()
        .expect("create junction");
    assert!(status.success());

    assert!(create_store(&build).is_err());
    assert!(
        fs::read_dir(outside)
            .expect("outside contents")
            .next()
            .is_none()
    );
}

#[cfg(windows)]
#[test]
fn create_rejects_lease_directory_junction() {
    let temp = tempdir().expect("temp dir");
    let build = temp.path().join("build");
    let runs = build.join("v8-ci");
    let outside = temp.path().join("outside-leases");
    fs::create_dir_all(&runs).expect("runs dir");
    fs::create_dir(&outside).expect("outside leases");
    let status = Command::new("cmd")
        .args(["/c", "mklink", "/J"])
        .arg(runs.join(".leases"))
        .arg(&outside)
        .status()
        .expect("lease junction");
    assert!(status.success());

    assert!(create_store(&build).is_err());
    assert!(
        fs::read_dir(outside)
            .expect("outside contents")
            .next()
            .is_none()
    );
}

#[cfg(windows)]
#[test]
fn publication_rejects_junction_escape() {
    let temp = tempdir().expect("temp dir");
    let outside = temp.path().join("outside");
    fs::create_dir(&outside).expect("outside dir");
    fs::write(outside.join("stage.dt"), b"outside").expect("outside stage");
    let mut store = create_store(&temp.path().join("build")).expect("create store");
    let junction = store.root().join("staging-link");
    let status = Command::new("cmd")
        .args(["/c", "mklink", "/J"])
        .arg(&junction)
        .arg(&outside)
        .status()
        .expect("create junction");
    assert!(status.success());

    assert!(
        store
            .publish_artifact(
                &junction.join("stage.dt"),
                &destination("prepared/prepared.dt")
            )
            .is_err()
    );
}

#[test]
fn cleanup_deletes_only_registered_database_payloads() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("create store");
    let payload = store.root().join("prepared/1Cv8.1CD");
    let ibcmd = store.root().join("ibcmd-data");
    let runner_ibcmd = store.root().join("steps/v8.make.cf/attempt-1/private/runner-work/ibcmd-data");
    let seed = store.root().join("seed/1Cv8.1CD");
    let log = store.root().join("steps/prepare/stdout.log");
    write_file(&payload, b"database");
    write_file(&ibcmd.join("data.bin"), b"database");
    write_file(&runner_ibcmd.join("data.bin"), b"database");
    write_file(&seed, b"seed");
    write_file(&log, b"log");
    store
        .register_infobase(DatabasePayloadKind::PreparedOneCd, &payload)
        .expect("register prepared");
    store
        .register_infobase(DatabasePayloadKind::IbcmdData, &ibcmd)
        .expect("register ibcmd");
    store
        .register_infobase(DatabasePayloadKind::IbcmdData, &runner_ibcmd)
        .expect("register modern runner ibcmd");

    let outcome = store.cleanup_infobases().expect("cleanup");
    assert!(outcome.remaining.is_empty());
    assert_eq!(outcome.total_bytes, 24);
    assert_eq!(outcome.entries[0].kind, DatabasePayloadKind::PreparedOneCd);
    assert!(!payload.exists());
    assert!(!ibcmd.exists());
    assert!(!runner_ibcmd.exists());
    assert_eq!(fs::read(seed).expect("seed preserved"), b"seed");
    assert_eq!(fs::read(log).expect("log preserved"), b"log");
}

#[test]
fn clean_local_removes_only_eligible_run_directories() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("create store");
    let run_root = store.root().to_path_buf();
    write_file(&run_root.join("results/summary.json"), b"{}");
    store
        .finish(AppExitCode::Success, false)
        .expect("finish local run");
    drop(store);
    let unrelated = temp.path().join("v8-ci/not-a-run");
    fs::create_dir(&unrelated).expect("create unrelated directory");

    let report = RunStore::clean_local(
        temp.path(),
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: None,
            dry_run: false,
        },
    )
    .expect("clean local runs");

    assert_eq!(report.removed, 1);
    assert_eq!(report.actions[0].outcome, CleanActionOutcome::Removed);
    assert!(!run_root.exists());
    assert!(unrelated.exists());
}

#[test]
fn clean_local_dry_run_and_safety_gates_preserve_runs() {
    let temp = tempdir().expect("temp dir");
    let mut active = create_store(temp.path()).expect("active store");
    active
        .finish(AppExitCode::Success, false)
        .expect("finish active run");
    let active_root = active.root().to_path_buf();

    let mut retained = create_store(temp.path()).expect("retained store");
    retained
        .finish_with_retention(AppExitCode::Test, true)
        .expect("finish retained run");
    let retained_root = retained.root().to_path_buf();
    drop(retained);

    let mut recent = create_store(temp.path()).expect("recent store");
    recent
        .finish(AppExitCode::Success, false)
        .expect("finish recent run");
    let recent_root = recent.root().to_path_buf();
    let recent_record: serde_json::Value =
        serde_json::from_slice(&fs::read(recent_root.join("run.json")).unwrap()).unwrap();
    let completion = recent_record["started_unix_ms"].as_u64().unwrap() as u128
        + recent_record["duration_ms"].as_u64().unwrap() as u128;
    drop(recent);

    let report = RunStore::clean_local(
        temp.path(),
        &CleanOptions {
            run_id: None,
            completed_before_unix_ms: completion,
            root_id: None,
            dry_run: true,
        },
    )
    .expect("dry-run local clean");

    assert_eq!(report.removed, 0);
    assert!(report.actions.is_empty());
    assert!(active_root.exists());
    assert!(retained_root.exists());
    assert!(recent_root.exists());
}

#[test]
fn cleanup_failure_changes_success_to_infra_and_records_remaining_path() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("create store");
    let payload = store.root().join("prepared/prepared.dt");
    write_file(&payload, b"database");
    store
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .expect("register dump");
    fs::remove_file(&payload).expect("replace file");
    fs::create_dir(&payload).expect("directory at file path");
    fs::write(payload.join("still-present"), b"database").expect("directory contents");

    assert_eq!(
        store
            .finish(AppExitCode::Success, false)
            .expect("finish persists failure"),
        AppExitCode::Infra
    );
    let json = run_json(&store);
    assert_eq!(json["terminal_exit"], "infra");
    assert_eq!(json["cleanup"]["remaining"][0], "prepared/prepared.dt");
    assert_eq!(json["cleanup"]["entries"][0]["kind"], "prepared-dump");
    assert!(json["cleanup"]["entries"][0]["error"]["operation"].is_string());
    assert_eq!(json["cleanup"]["entries"][0]["bytes"], 8);
    assert_eq!(json["cleanup"]["total_bytes"], 0);
}

#[test]
fn cleanup_records_size_inspection_failure_structurally() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let payload = store.root().join("prepared/prepared.dt");
    write_file(&payload, b"database");
    store
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .expect("register");
    fs::remove_file(&payload).expect("remove before cleanup");

    let outcome = store.cleanup_infobases().expect("cleanup missing payload");
    assert_eq!(outcome.total_bytes, 0);
    assert!(outcome.entries[0].error.is_none());
    assert_eq!(
        outcome.entries[0]
            .size_error
            .as_ref()
            .expect("size error")
            .operation,
        v8_ci::run_store::CleanupOperation::InspectSize
    );
}

#[test]
fn active_lease_blocks_reconciliation_and_retention_survives_abandonment() {
    let temp = tempdir().expect("temp dir");
    let mut active = create_store(temp.path()).expect("create store");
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
    assert_eq!(report.cleaned, 0);
    assert!(payload.exists());
}

#[test]
fn exact_manual_cleanup_reopens_only_a_terminal_retained_run_and_keeps_results() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("create store");
    let payload = store.root().join("prepared/prepared.dt");
    let result = store.root().join("results/release.cf");
    write_file(&payload, b"database");
    write_file(&result, b"release");
    store
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .unwrap();
    store
        .finish_with_retention(AppExitCode::Test, true)
        .unwrap();
    assert_eq!(store.cleanup_retained_run().unwrap(), AppExitCode::Test);
    assert!(!payload.exists());
    assert!(result.exists());
    assert!(
        store.cleanup_retained_run().is_err(),
        "manual cleanup cannot reopen a non-retained run"
    );
}

#[test]
fn manual_cleanup_finalizes_an_abandoned_running_run() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("create store");
    let payload = store.root().join("prepared/prepared.dt");
    let result = store.root().join("results/release.cf");
    write_file(&payload, b"database");
    write_file(&result, b"release");
    store
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .expect("register dump");

    assert_eq!(
        store
            .cleanup_abandoned_run()
            .expect("cleanup abandoned run"),
        AppExitCode::Cancelled
    );
    assert!(!payload.exists());
    assert!(result.exists());
    assert!(
        store.cleanup_abandoned_run().is_err(),
        "manual cleanup cannot reopen a completed run"
    );
}

#[test]
fn registration_rejects_arbitrary_database_paths() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("create store");
    let seed = store.root().join("seed/1Cv8.1CD");
    write_file(&seed, b"seed");
    assert!(matches!(
        store.register_infobase(DatabasePayloadKind::PreparedOneCd, &seed),
        Err(RunStoreError::InvalidDatabasePath { .. })
    ));
}

#[cfg(unix)]
#[test]
fn managed_file_infobase_allocation_rejects_symlink_before_writing_or_registering() {
    use std::os::unix::fs::symlink;

    let temp = tempdir().expect("temp dir");
    let outside = temp.path().join("outside");
    fs::create_dir(&outside).expect("outside directory");
    let sentinel = outside.join("1Cv8.1CD");
    fs::write(&sentinel, b"preserve").expect("outside sentinel");
    let mut store = create_store(temp.path()).expect("store");
    let step = store.root().join("steps/v8-make-cf");
    fs::create_dir_all(&step).expect("step directory");
    symlink(&outside, step.join("infobase")).expect("infobase symlink");
    let database = step.join("infobase/1Cv8.1CD");

    assert!(matches!(
        store.allocate_file_infobase(DatabasePayloadKind::StepInfobase, &database),
        Err(RunStoreError::ReparsePoint { .. }) | Err(RunStoreError::Io { .. })
    ));
    assert_eq!(fs::read(&sentinel).expect("outside sentinel"), b"preserve");
    assert_eq!(run_json(&store)["database_payloads"], serde_json::json!([]));
}

#[cfg(windows)]
#[test]
fn managed_file_infobase_allocation_rejects_junction_before_writing_or_registering() {
    let temp = tempdir().expect("temp dir");
    let outside = temp.path().join("outside");
    fs::create_dir(&outside).expect("outside directory");
    let sentinel = outside.join("1Cv8.1CD");
    fs::write(&sentinel, b"preserve").expect("outside sentinel");
    let mut store = create_store(temp.path()).expect("store");
    let step = store.root().join("steps/v8-make-cf");
    fs::create_dir_all(&step).expect("step directory");
    let junction = step.join("infobase");
    let status = Command::new("cmd")
        .args(["/c", "mklink", "/J"])
        .arg(&junction)
        .arg(&outside)
        .status()
        .expect("create junction");
    assert!(status.success());
    let database = junction.join("1Cv8.1CD");

    assert!(matches!(
        store.allocate_file_infobase(DatabasePayloadKind::StepInfobase, &database),
        Err(RunStoreError::ReparsePoint { .. }) | Err(RunStoreError::Io { .. })
    ));
    assert_eq!(fs::read(&sentinel).expect("outside sentinel"), b"preserve");
    assert_eq!(run_json(&store)["database_payloads"], serde_json::json!([]));
}

#[test]
fn managed_file_infobase_allocation_leaves_database_creation_to_initializer() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let database = store.root().join("steps/v8-make-cf/infobase/1Cv8.1CD");

    store
        .allocate_file_infobase(DatabasePayloadKind::StepInfobase, &database)
        .expect("allocate managed infobase directory");

    assert!(database.parent().expect("database parent").is_dir());
    assert!(
        !database.exists(),
        "CREATEINFOBASE, not allocator, must create 1Cv8.1CD"
    );
    let record = run_json(&store);
    let payloads = record["database_payloads"]
        .as_array()
        .expect("database payloads");
    assert_eq!(payloads.len(), 1);
    assert_eq!(payloads[0]["kind"], "step-infobase");
    assert_eq!(
        payloads[0]["relative"]
            .as_str()
            .expect("payload relative")
            .replace('\\', "/"),
        "steps/v8-make-cf/infobase"
    );
}

#[test]
fn managed_file_infobase_verification_requires_a_regular_database_file() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let database = store.root().join("steps/v8-make-cf/infobase/1Cv8.1CD");
    store
        .allocate_file_infobase(DatabasePayloadKind::StepInfobase, &database)
        .expect("allocate managed infobase directory");

    assert!(store.verify_file_infobase(&database).is_err());
    fs::create_dir(&database).expect("invalid database directory");
    assert!(store.verify_file_infobase(&database).is_err());
    fs::remove_dir(&database).expect("remove invalid database directory");
    fs::write(&database, b"initialized").expect("initialized database");
    store
        .verify_file_infobase(&database)
        .expect("regular managed database");
}

#[test]
fn run_json_never_contains_secret_bearing_exec_details() {
    let temp = tempdir().expect("temp dir");
    let mut config = resolved_config();
    config.pipelines.insert(
        "ci".to_owned(),
        PipelineConfig {
            execution_mode: Default::default(),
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
    let mut store = RunStore::create(temp.path(), config.redactions.clone()).expect("store");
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

#[test]
fn attempt_failure_reason_is_typed_and_redacted() {
    let temp = tempdir().expect("temp dir");
    let secret = "attempt-secret";
    let mut store = RunStore::create(
        temp.path(),
        RedactionSet::from_secrets([SecretString::new(secret)]),
    )
    .expect("store");
    let step = StepId::new("v8.test.yaxunit");

    store
        .record_attempt_error(
            step.as_str(),
            "runner.contract",
            &format!("malformed envelope contained {secret}"),
        )
        .expect("record attempt error");
    store
        .record_attempt(&step, 1, "infra-failed", 3)
        .expect("record attempt");

    let run = fs::read_to_string(store.root().join("run.json")).expect("run json");
    assert!(!run.contains(secret));
    let record: serde_json::Value = serde_json::from_str(&run).expect("run record");
    assert_eq!(
        record["attempt_history"][step.as_str()][0]["reason"]["code"],
        "runner.contract"
    );
    assert!(
        record["attempt_history"][step.as_str()][0]["reason"]["message"]
            .as_str()
            .expect("attempt message")
            .contains("[REDACTED]")
    );
}

#[test]
fn latest_attempt_failure_does_not_resurrect_older_reasons() {
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let step = StepId::new("v8.test.va.1");
    assert_eq!(store.latest_attempt_failure(step.as_str()), None);
    store
        .record_attempt_reason(step.as_str(), "server.infobase.corrupted", "corrupted")
        .unwrap();
    store.record_attempt(&step, 1, "infra-failed", 1).unwrap();
    assert_eq!(
        store.latest_attempt_failure(step.as_str()),
        Some(("server.infobase.corrupted", "corrupted"))
    );
    store.record_attempt(&step, 2, "succeeded", 1).unwrap();
    assert_eq!(store.latest_attempt_failure(step.as_str()), None);
    store.record_attempt(&step, 3, "infra-failed", 1).unwrap();
    assert_ne!(
        store
            .latest_attempt_failure(step.as_str())
            .map(|(code, _)| code),
        Some("server.infobase.corrupted")
    );
}

#[test]
fn transitions_require_plan_identity_legal_edges_and_redact_reasons() {
    let temp = tempdir().expect("temp dir");
    let config = resolved_config();
    let plan = Planner::build(&config, "ci").expect("plan");
    let mut store = RunStore::create(temp.path(), config.redactions.clone()).expect("store");
    store.write_plan(&plan).expect("plan");
    let prepare = StepId::new("v8.prepare");

    assert!(matches!(
        store.transition(&StepId::new("unknown"), StepState::Ready),
        Err(RunStoreError::UnknownStep { .. })
    ));
    assert!(matches!(
        store.transition(&prepare, StepState::Succeeded),
        Err(RunStoreError::IllegalTransition { .. })
    ));
    store
        .transition(
            &prepare,
            StepState::Cancelled {
                reason: StateReason::new(ReasonCode::Cancelled, "config-secret stopped"),
            },
        )
        .expect("legal terminal transition");
    let json = fs::read_to_string(store.root().join("run.json")).expect("run json");
    assert!(!json.contains("config-secret"));
    assert!(json.contains("[REDACTED]"));
}

#[test]
fn plan_initialization_is_one_shot() {
    let temp = tempdir().expect("temp dir");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    let mut store = create_store(temp.path()).expect("store");
    store.write_plan(&plan).expect("initial plan");

    assert!(matches!(
        store.write_plan(&plan),
        Err(RunStoreError::PlanAlreadyWritten)
    ));
}

#[test]
fn terminal_run_rejects_further_mutation() {
    let temp = tempdir().expect("temp dir");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    let mut store = create_store(temp.path()).expect("store");
    store.write_plan(&plan).expect("plan");
    store.finish(AppExitCode::Success, false).expect("finish");
    let stage = store.root().join("staging/stage.dt");
    write_file(&stage, b"artifact");

    for result in [
        store.write_plan(&plan),
        store
            .transition(&StepId::new("v8.prepare"), StepState::Ready)
            .map(|_| ()),
        store
            .publish_artifact(&stage, &destination("prepared/prepared.dt"))
            .map(|_| ()),
        store
            .register_infobase(DatabasePayloadKind::PreparedDump, &stage)
            .map(|_| ()),
        store.cleanup_infobases().map(|_| ()),
        store.finish(AppExitCode::Success, false).map(|_| ()),
    ] {
        assert!(matches!(result, Err(RunStoreError::NotRunning { .. })));
    }
}

#[cfg(windows)]
#[test]
fn publication_rejects_destination_junction_escape() {
    let temp = tempdir().expect("temp dir");
    let outside = temp.path().join("outside");
    fs::create_dir(&outside).expect("outside dir");
    let mut store = create_store(&temp.path().join("build")).expect("store");
    let prepared = store.root().join("prepared");
    fs::create_dir(&prepared).expect("prepared");
    let status = Command::new("cmd")
        .args(["/c", "mklink", "/J"])
        .arg(prepared.join("escape"))
        .arg(&outside)
        .status()
        .expect("junction");
    assert!(status.success());
    let stage = store.root().join("staging/stage.dt");
    fs::create_dir_all(stage.parent().expect("staging parent")).expect("staging");
    fs::write(&stage, b"artifact").expect("stage");

    assert!(
        store
            .publish_artifact(&stage, &destination("prepared/escape/artifact.dt"))
            .is_err()
    );
    assert!(!outside.join("artifact.dt").exists());
}

#[test]
fn active_lease_is_checked_before_tampered_state_is_parsed() {
    let temp = tempdir().expect("temp dir");
    let store = create_store(temp.path()).expect("store");
    fs::write(store.root().join("run.json"), b"not json").expect("tamper state");

    let report = RunStore::reconcile(temp.path()).expect("active run skipped");
    assert_eq!(report.active, 1);
    assert_eq!(report.failed, 0);
}

#[test]
fn reconciliation_resumes_terminalizing_cleanup_after_crash() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let payload = store.root().join("prepared/prepared.dt");
    write_file(&payload, b"database");
    store
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .expect("register");
    let mut json = run_json(&store);
    json["lifecycle"] = serde_json::json!({
        "phase": "terminalizing",
        "requested": "test",
        "retain": false
    });
    fs::write(
        store.root().join("run.json"),
        serde_json::to_vec_pretty(&json).expect("serialize crash state"),
    )
    .expect("write crash state");
    drop(store);

    let report = RunStore::reconcile(temp.path()).expect("resume cleanup");
    assert_eq!(report.cleaned, 1);
    assert!(!payload.exists());
}

#[test]
fn reconciliation_finalizes_terminalizing_run_after_cleanup_was_persisted() {
    let temp = tempdir().expect("temp dir");
    let store = create_store(temp.path()).expect("store");
    let root = store.root().to_path_buf();
    let mut json = run_json(&store);
    json["lifecycle"] = serde_json::json!({
        "phase": "terminalizing",
        "requested": "test",
        "retain": false
    });
    json["database_payloads"] = serde_json::json!([]);
    fs::write(
        root.join("run.json"),
        serde_json::to_vec_pretty(&json).expect("serialize crash state"),
    )
    .expect("write crash state");
    drop(store);

    let report = RunStore::reconcile(temp.path()).expect("finalize run");
    assert_eq!(report.cleaned, 1);
    let json: serde_json::Value =
        serde_json::from_slice(&fs::read(root.join("run.json")).expect("record")).expect("json");
    assert_eq!(json["lifecycle"]["phase"], "terminal");
    assert_eq!(json["terminal_exit"], "test");
}

#[test]
fn reconciliation_preserves_terminalizing_retention_after_crash() {
    let temp = tempdir().expect("temp dir");
    let mut store = create_store(temp.path()).expect("store");
    let payload = store.root().join("prepared/prepared.dt");
    write_file(&payload, b"database");
    store
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .expect("register");
    let mut json = run_json(&store);
    json["lifecycle"] = serde_json::json!({
        "phase": "terminalizing",
        "requested": "test",
        "retain": true
    });
    fs::write(
        store.root().join("run.json"),
        serde_json::to_vec_pretty(&json).expect("serialize crash state"),
    )
    .expect("write crash state");
    drop(store);

    let report = RunStore::reconcile(temp.path()).expect("finalize retention");
    assert_eq!(report.cleaned, 0);
    assert!(payload.exists());
    let json: serde_json::Value = serde_json::from_slice(
        &fs::read(
            payload
                .parent()
                .expect("parent")
                .parent()
                .expect("run")
                .join("run.json"),
        )
        .expect("record"),
    )
    .expect("json");
    assert_eq!(json["lifecycle"]["retained"], true);
}

#[test]
fn reconciliation_recovers_published_artifact_from_durable_intent() {
    let temp = tempdir().expect("temp dir");
    let store = create_store(temp.path()).expect("store");
    let artifact = store.root().join("prepared/prepared.dt");
    write_file(&artifact, b"artifact");
    let mut json = run_json(&store);
    json["publication"] = serde_json::json!({
        "staged": "staging/stage.dt",
        "destination": "prepared/prepared.dt",
        "metadata": {
            "relative_path": "prepared/prepared.dt",
            "size": 8,
            "sha256": "c7c5c1d70c5dec4416ab6158afd0b223ef40c29b1dc1f97ed9428b94d4cadb1c"
        }
    });
    fs::write(
        store.root().join("run.json"),
        serde_json::to_vec_pretty(&json).expect("serialize intent"),
    )
    .expect("write intent");
    let root = store.root().to_path_buf();
    drop(store);

    RunStore::reconcile(temp.path()).expect("recover intent");
    let json: serde_json::Value =
        serde_json::from_slice(&fs::read(root.join("run.json")).expect("record")).expect("json");
    assert!(json["publication"].is_null());
    assert_eq!(json["artifacts"]["prepared/prepared.dt"]["size"], 8);
}

#[test]
fn reconciliation_retries_pre_replacement_publication_intent() {
    let temp = tempdir().expect("temp dir");
    let store = create_store(temp.path()).expect("store");
    let root = store.root().to_path_buf();
    write_file(&root.join("staging/stage.dt"), b"artifact");
    write_file(&root.join("prepared/prepared.dt"), b"old-data");
    let mut json = run_json(&store);
    json["publication"] = serde_json::json!({
        "staged": "staging/stage.dt",
        "destination": "prepared/prepared.dt",
        "metadata": {
            "relative_path": "prepared/prepared.dt",
            "size": 8,
            "sha256": "c7c5c1d70c5dec4416ab6158afd0b223ef40c29b1dc1f97ed9428b94d4cadb1c"
        }
    });
    fs::write(
        root.join("run.json"),
        serde_json::to_vec_pretty(&json).expect("serialize intent"),
    )
    .expect("write intent");
    drop(store);

    let report = RunStore::reconcile(temp.path()).expect("retry publication");
    assert_eq!(report.failed, 0);
    assert_eq!(
        fs::read(root.join("prepared/prepared.dt")).expect("artifact"),
        b"artifact"
    );
    let json: serde_json::Value =
        serde_json::from_slice(&fs::read(root.join("run.json")).expect("record")).expect("json");
    assert!(json["publication"].is_null());
    assert_eq!(
        json["artifacts"]["prepared/prepared.dt"]["sha256"],
        "c7c5c1d70c5dec4416ab6158afd0b223ef40c29b1dc1f97ed9428b94d4cadb1c"
    );
}

#[test]
fn reconciliation_records_infra_when_missing_stage_does_not_match_hash() {
    let temp = tempdir().expect("temp dir");
    let store = create_store(temp.path()).expect("store");
    let root = store.root().to_path_buf();
    write_file(&root.join("prepared/prepared.dt"), b"old-data");
    let mut json = run_json(&store);
    json["publication"] = serde_json::json!({
        "staged": "staging/stage.dt",
        "destination": "prepared/prepared.dt",
        "metadata": {
            "relative_path": "prepared/prepared.dt",
            "size": 8,
            "sha256": "c7c5c1d70c5dec4416ab6158afd0b223ef40c29b1dc1f97ed9428b94d4cadb1c"
        }
    });
    fs::write(
        root.join("run.json"),
        serde_json::to_vec_pretty(&json).expect("serialize intent"),
    )
    .expect("write intent");
    drop(store);

    let report = RunStore::reconcile(temp.path()).expect("record ambiguity");
    assert_eq!(report.failed, 1);
    let json: serde_json::Value =
        serde_json::from_slice(&fs::read(root.join("run.json")).expect("record")).expect("json");
    assert!(json["publication"].is_object());
    assert_eq!(json["publication_failure"]["classification"], "infra");
    assert_eq!(json["publication_failure"]["kind"], "content-mismatch");
}

#[test]
fn reconciliation_does_not_mutate_ordinary_abandoned_running_run() {
    let temp = tempdir().expect("temp dir");
    let store = create_store(temp.path()).expect("store");
    let root = store.root().to_path_buf();
    let before = fs::read(root.join("run.json")).expect("record before");
    drop(store);

    let report = RunStore::reconcile(temp.path()).expect("reconcile running run");
    assert_eq!(report.cleaned, 0);
    assert_eq!(report.failed, 0);
    assert_eq!(
        fs::read(root.join("run.json")).expect("record after"),
        before
    );
}

#[cfg(unix)]
#[test]
fn posix_json_replacement_stays_bound_to_pinned_run_directory() {
    use std::os::unix::fs::symlink;

    let temp = tempdir().expect("temp dir");
    let plan = Planner::build(&resolved_config(), "ci").expect("plan");
    let mut store = create_store(temp.path()).expect("store");
    store.write_plan(&plan).expect("plan");
    let original = store.root().to_path_buf();
    let pinned = original.with_extension("pinned");
    fs::rename(&original, &pinned).expect("move run directory");
    let outside = temp.path().join("outside");
    fs::create_dir(&outside).expect("outside directory");
    fs::write(outside.join("run.json"), b"outside").expect("outside state");
    symlink(&outside, &original).expect("replacement symlink");

    store
        .transition(&StepId::new("v8.prepare"), StepState::Ready)
        .expect("capability-relative transition");
    assert_eq!(
        fs::read(outside.join("run.json")).expect("outside state"),
        b"outside"
    );
    assert_ne!(
        fs::read(pinned.join("run.json")).expect("pinned state"),
        b"outside"
    );
}

#[cfg(unix)]
#[test]
fn posix_cleanup_rejects_symlink_payload_swap() {
    use std::os::unix::fs::symlink;

    let temp = tempdir().expect("temp dir");
    let outside = temp.path().join("outside.dt");
    fs::write(&outside, b"preserve").expect("outside payload");
    let mut store = create_store(temp.path()).expect("store");
    let payload = store.root().join("prepared/prepared.dt");
    write_file(&payload, b"database");
    store
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .expect("register");
    fs::remove_file(&payload).expect("remove registered payload");
    symlink(&outside, &payload).expect("payload symlink");

    let outcome = store.cleanup_infobases().expect("confined cleanup");
    assert_eq!(outcome.remaining, vec!["prepared/prepared.dt".to_owned()]);
    assert_eq!(fs::read(outside).expect("outside preserved"), b"preserve");
}

#[test]
fn tampered_cleanup_target_cannot_escape_run_root() {
    let temp = tempdir().expect("temp dir");
    let outside = temp.path().join("outside.dt");
    fs::write(&outside, b"preserve").expect("outside");
    let store = create_store(temp.path()).expect("store");
    let mut json = run_json(&store);
    json["database_payloads"] = serde_json::json!([{
        "kind": "prepared-dump",
        "relative": "../outside.dt"
    }]);
    json["lifecycle"] = serde_json::json!({
        "phase": "terminalizing",
        "requested": "success",
        "retain": false
    });
    fs::write(
        store.root().join("run.json"),
        serde_json::to_vec_pretty(&json).expect("tampered json"),
    )
    .expect("write tampered record");
    drop(store);

    let report = RunStore::reconcile(temp.path()).expect("confined reconcile");
    assert_eq!(report.failed, 1);
    assert_eq!(fs::read(&outside).expect("outside preserved"), b"preserve");
}

#[cfg(windows)]
#[test]
fn reconciliation_rejects_run_directory_junction() {
    let temp = tempdir().expect("temp dir");
    let store = create_store(temp.path()).expect("store");
    let run_root = store.root().to_path_buf();
    let record = fs::read(run_root.join("run.json")).expect("record");
    drop(store);
    let backup = temp.path().join("backup");
    fs::rename(&run_root, &backup).expect("move original run");
    let outside = temp.path().join("outside-run");
    fs::create_dir(&outside).expect("outside run");
    fs::write(outside.join("run.json"), record).expect("outside record");
    let sentinel = outside.join("sentinel");
    fs::write(&sentinel, b"preserve").expect("sentinel");
    let status = Command::new("cmd")
        .args(["/c", "mklink", "/J"])
        .arg(&run_root)
        .arg(&outside)
        .status()
        .expect("run junction");
    assert!(status.success());

    let report = RunStore::reconcile(temp.path()).expect("reject junction");
    assert_eq!(report.failed, 1);
    assert_eq!(fs::read(sentinel).expect("sentinel preserved"), b"preserve");
}

#[test]
fn child_process_lease_helper() {
    let Ok(root) = env::var("V8_CI_LEASE_CHILD") else {
        return;
    };
    let report = RunStore::reconcile(Path::new(&root)).expect("child reconcile");
    assert_eq!(report.active, 1);
}

#[test]
fn lease_exclusion_is_cross_process() {
    let temp = tempdir().expect("temp dir");
    let _store = create_store(temp.path()).expect("store");
    let status = std::process::Command::new(env::current_exe().expect("test executable"))
        .args(["--exact", "child_process_lease_helper", "--nocapture"])
        .env("V8_CI_LEASE_CHILD", temp.path())
        .status()
        .expect("child process");
    assert!(status.success());
}

#[cfg(windows)]
#[test]
fn lease_exclusion_survives_lease_path_replacement() {
    let temp = tempdir().expect("temp dir");
    let store = create_store(temp.path()).expect("store");
    let run_id = store.root().file_name().expect("run id").to_string_lossy();
    let lease = temp
        .path()
        .join("v8-ci/.leases")
        .join(format!("{run_id}.lock"));
    if !lease.exists() {
        fs::write(&lease, b"path marker").expect("lease path marker");
    }
    let replaced = lease.with_extension("replaced");
    fs::rename(&lease, &replaced).expect("replace locked lease path");
    fs::write(&lease, b"replacement").expect("replacement lease");

    let status = std::process::Command::new(env::current_exe().expect("test executable"))
        .args(["--exact", "child_process_lease_helper", "--nocapture"])
        .env("V8_CI_LEASE_CHILD", temp.path())
        .status()
        .expect("child process");
    assert!(status.success());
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
    let mut policy = v8_ci::config::HostPolicy::deny_all();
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

fn destination(path: &str) -> ArtifactDestination {
    ArtifactDestination::new(path).expect("valid artifact destination")
}

fn create_store(path: &Path) -> Result<RunStore, RunStoreError> {
    RunStore::create(path, RedactionSet::default())
}
#[test]
fn exact_clean_local_preview_and_delete_only_fresh_target() {
    let temp = tempdir().unwrap();
    let mut target = create_store(temp.path()).unwrap();
    target.finish(AppExitCode::Success, false).unwrap();
    let target_path = target.root().to_owned();
    let id = target_path
        .file_name()
        .unwrap()
        .to_str()
        .unwrap()
        .to_owned();
    drop(target);
    let mut other = create_store(temp.path()).unwrap();
    other.finish(AppExitCode::Success, false).unwrap();
    let other_path = other.root().to_owned();
    drop(other);
    let corrupt = temp
        .path()
        .join("v8-ci")
        .join(uuid::Uuid::new_v4().to_string());
    fs::create_dir(&corrupt).unwrap();
    fs::write(corrupt.join("run.json"), b"broken").unwrap();
    let mut options = CleanOptions {
        run_id: Some(id.clone()),
        root_id: Some("local".into()),
        completed_before_unix_ms: 0,
        dry_run: true,
    };
    let report = RunStore::clean_local(temp.path(), &options).unwrap();
    assert_eq!(report.examined, 1);
    assert_eq!(report.failed, 0);
    assert_eq!(report.actions.len(), 1);
    assert_eq!(report.actions[0].run_id, id);
    assert_eq!(report.actions[0].outcome, CleanActionOutcome::WouldRemove);
    assert!(target_path.exists());
    options.dry_run = false;
    let report = RunStore::clean_local(temp.path(), &options).unwrap();
    assert_eq!(report.removed, 1);
    assert!(!target_path.exists());
    assert!(other_path.exists());
    assert!(corrupt.exists());
}

#[test]
fn exact_clean_local_requires_local_root_and_preserves_active_retained_and_resources() {
    let temp = tempdir().unwrap();
    let mut store = create_store(temp.path()).unwrap();
    store.finish(AppExitCode::Success, false).unwrap();
    let run = store.root().to_owned();
    let mut options = CleanOptions {
        run_id: Some(run.file_name().unwrap().to_str().unwrap().into()),
        root_id: None,
        completed_before_unix_ms: u128::MAX,
        dry_run: false,
    };
    assert!(RunStore::clean_local(temp.path(), &options).is_err());
    options.root_id = Some("default".into());
    assert!(RunStore::clean_local(temp.path(), &options).is_err());
    options.root_id = Some("local".into());
    assert_eq!(
        RunStore::clean_local(temp.path(), &options)
            .unwrap()
            .removed,
        0
    );
    drop(store);
    let file = run.join("run.json");
    let original: serde_json::Value = serde_json::from_slice(&fs::read(&file).unwrap()).unwrap();
    for (pointer, value) in [
        ("/lifecycle/retained", serde_json::json!(true)),
        ("/cleanup/remaining", serde_json::json!(["prepared/db"])),
        (
            "/database_payloads",
            serde_json::json!([{"kind":"prepared-dump","relative":"prepared/prepared.dt"}]),
        ),
    ] {
        let mut record = original.clone();
        *record.pointer_mut(pointer).unwrap() = value;
        fs::write(&file, serde_json::to_vec(&record).unwrap()).unwrap();
        let report = RunStore::clean_local(temp.path(), &options).unwrap();
        assert_eq!(report.failed, 0);
        assert_eq!(report.skipped, 1);
        assert_eq!(report.removed, 0);
        assert!(run.exists());
    }
}

#[test]
fn concurrent_group_attempt_reasons_remain_with_their_group() {
    let temp = tempfile::tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store
        .record_attempt_error(
            "v8.test.va.1/attempt-1",
            "first.failure",
            "first group failed",
        )
        .unwrap();
    store
        .record_attempt_warning(
            "v8.test.va.2/attempt-1",
            "second.failure",
            "second group failed",
        )
        .unwrap();
    store
        .record_attempt(&StepId::new("v8.test.va.1"), 1, "infra-failed", 1)
        .unwrap();
    store
        .record_attempt(&StepId::new("v8.test.va.2"), 1, "test-failed", 1)
        .unwrap();
    let summary = store.summary_value(AppExitCode::Infra);
    assert_eq!(
        summary["attempt_history"]["v8.test.va.1"][0]["reason"]["code"],
        "first.failure"
    );
    assert_eq!(
        summary["attempt_history"]["v8.test.va.2"][0]["reason"]["code"],
        "second.failure"
    );
}

#[test]
fn parallel_server_barriers_are_persisted_and_released_independently() {
    let temp = tempfile::tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    for (group, database) in [("v8.test.va.1", "first"), ("v8.test.va.2", "second")] {
        let destination = store
            .root()
            .join(format!("staging/cf/{group}/session-barrier.cf"));
        store
            .begin_group_server_barrier(group, &format!("Srvr=host;Ref={database}"), &destination)
            .unwrap();
        store
            .advance_group_server_barrier(group, v8_ci::run_store::ServerBarrierPhase::Denied)
            .unwrap();
    }
    assert_eq!(
        run_json(&store)["server_group_barriers"]
            .as_object()
            .unwrap()
            .len(),
        2
    );
    assert!(store.cleanup_infobases().is_err());
    store.clear_group_server_barrier("v8.test.va.1").unwrap();
    assert_eq!(store.group_server_barriers().len(), 1);
    assert!(store.cleanup_infobases().is_err());
    assert_eq!(
        store.group_server_barriers()["v8.test.va.2"].reference,
        "Srvr=host;Ref=second"
    );
    store.clear_group_server_barrier("v8.test.va.2").unwrap();
    assert!(store.cleanup_infobases().is_ok());
}

#[test]
fn unsafe_consumer_cannot_be_cleaned_while_its_process_may_be_running() {
    let temp = tempfile::tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    for stage in ["v8.syntax", "v8.test.yaxunit", "v8.test.va.1"] {
        store.mark_consumer_unsafe(stage).unwrap();
        assert!(!store.consumer_resources_quiescent());
        assert!(store.cleanup_consumer_infobases(stage).is_err());
    }
}

#[test]
fn syntax_statistics_are_saved_as_test_statistics() {
    let temp = tempfile::tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store
        .record_test_statistics(
            "v8.syntax",
            v8_ci::run_store::TestStatistics {
                total: 1,
                passed: 0,
                failed: 1,
                skipped: 0,
                errors: 0,
            },
        )
        .unwrap();
    assert_eq!(
        run_json(&store)["test_statistics"]["v8.syntax"]["failed"],
        1
    );
}

#[test]
fn legacy_attempt_diagnostic_aliases_keep_the_public_step_reason() {
    let temp = tempfile::tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store
        .record_attempt_warning("va/attempt-1", "runner.test-failed", "VA failed")
        .unwrap();
    store
        .record_attempt(&StepId::new("v8.test.va"), 1, "test-failed", 1)
        .unwrap();
    let summary = store.summary_value(AppExitCode::Test);
    assert_eq!(
        summary["attempt_history"]["v8.test.va"][0]["reason"]["code"],
        "runner.test-failed"
    );
}

#[test]
fn test_statistics_accept_real_va_group_ids_and_reject_foreign_groups() {
    let temp = tempfile::tempdir().unwrap();
    let mut store = create_store(temp.path()).unwrap();
    let mut config = resolved_config();
    let pipeline = config.pipelines.get_mut("ci").unwrap();
    pipeline.steps.push(v8_ci::config::StepSpec::BuiltIn {
        needs: None,
        step: v8_ci::config::StepKind::Va,
        timeout: None,
        retry: 0,
        va_selection: Some(v8_ci::config::VaStepSelection {
            tag: vec!["sales".to_owned()],
            untag: vec![],
        }),
        extensions: None,
    });
    let plan = Planner::build(&config, "ci").unwrap();
    store.write_plan(&plan).unwrap();
    let statistics = v8_ci::run_store::TestStatistics {
        total: 1,
        passed: 1,
        failed: 0,
        skipped: 0,
        errors: 0,
    };
    let group = plan
        .nodes()
        .iter()
        .find(|node| node.va_group().is_some())
        .unwrap()
        .id();
    store
        .record_test_statistics(group.as_str(), statistics)
        .unwrap();
    assert!(matches!(
        store.record_test_statistics("v8.test.va.999", statistics),
        Err(RunStoreError::InvalidTestStatistics)
    ));
    assert_eq!(
        run_json(&store)["test_statistics"][group.as_str()]["total"],
        1
    );
}

#[test]
fn retry_cleanup_removes_only_the_requested_group_databases() {
    let temp = tempfile::tempdir().unwrap();
    let mut store = create_store(temp.path()).unwrap();
    for group in ["v8.test.va.1", "v8.test.va.2"] {
        let database = store
            .root()
            .join(format!("steps/{group}/attempt-1/infobase/1Cv8.1CD"));
        store
            .allocate_file_infobase(DatabasePayloadKind::StepInfobase, &database)
            .unwrap();
        fs::write(&database, group).unwrap();
    }
    let prepared = store.root().join("prepared/1Cv8.1CD");
    store
        .allocate_file_infobase(DatabasePayloadKind::PreparedOneCd, &prepared)
        .unwrap();
    fs::write(&prepared, b"prepared").unwrap();
    store.cleanup_va_group_infobases("v8.test.va.1").unwrap();
    assert!(
        !store
            .root()
            .join("steps/v8.test.va.1/attempt-1/infobase")
            .exists()
    );
    assert!(
        store
            .root()
            .join("steps/v8.test.va.2/attempt-1/infobase/1Cv8.1CD")
            .exists()
    );
    assert!(prepared.exists());
    assert!(
        store
            .cleanup_va_group_infobases("v8.test.va.barrier")
            .is_err()
    );
    let marker = store.root().join("staging/cf/v8.test.va.2/barrier.cf");
    store
        .begin_group_server_barrier("v8.test.va.2", "Srvr=host;Ref=second", &marker)
        .unwrap();
    assert!(store.cleanup_va_group_infobases("v8.test.va.2").is_err());
    assert!(
        store
            .root()
            .join("steps/v8.test.va.2/attempt-1/infobase/1Cv8.1CD")
            .exists()
    );
}

#[test]
fn va_execution_history_preserves_each_database_and_exact_container() {
    let temp = tempfile::tempdir().unwrap();
    let mut store = create_store(temp.path()).unwrap();
    store
        .begin_va_execution("v8.test.va.1", 1, "bases/va-1")
        .unwrap();
    store
        .note_va_container("v8.test.va.1/attempt-1", "owned-first")
        .unwrap();
    store
        .begin_va_execution("v8.test.va.1", 2, "bases/va-1-retry")
        .unwrap();
    store
        .note_va_container("v8.test.va.1/attempt-2", "owned-second")
        .unwrap();
    store
        .begin_va_execution("v8.test.va.2", 1, "bases/va-2")
        .unwrap();
    let record = run_json(&store);
    let attempts = &record["va_group_executions"]["v8.test.va.1"];
    assert_eq!(attempts[0]["container"], "owned-first");
    assert_eq!(attempts[1]["database"], "bases/va-1-retry");
    assert_eq!(attempts[1]["container"], "owned-second");
    assert_eq!(
        record["va_group_executions"]["v8.test.va.2"][0]["container"],
        serde_json::Value::Null
    );
    assert!(
        store
            .begin_va_execution("v8.test.va.barrier", 1, "base")
            .is_err()
    );
    assert!(
        store
            .begin_va_execution("v8.test.va.1", 2, "duplicate")
            .is_err()
    );
}

#[test]
fn recording_legacy_server_resources_preserves_registry_cleanup_identity() {
    use v8_ci::continuation::{ReservationIdentity, ReservationResource, ReservationStore};
    let temp = tempdir().unwrap();
    let registry_root = temp.path().join("legacy-locks");
    fs::create_dir(&registry_root).unwrap();
    let resource = ReservationResource::Server {
        cluster_id: "cluster".into(),
        reference: "prepare".into(),
    };
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store
        .record_server_resources(std::slice::from_ref(&resource))
        .unwrap();
    store
        .finish_with_retention(AppExitCode::Success, true)
        .unwrap();
    let root = store.root().to_owned();
    let id = root.file_name().unwrap().to_str().unwrap().to_owned();
    let mut record = run_json(&store);
    drop(store);
    record["server_resources"]["version"] = 1.into();
    record["server_resources"]["registry_root"] =
        serde_json::to_value(registry_root.canonicalize().unwrap()).unwrap();
    record["server_resources"]["identity"]["local_run"]["registry_root"] =
        record["server_resources"]["registry_root"].clone();
    let identity: ReservationIdentity =
        serde_json::from_value(record["server_resources"]["identity"].clone()).unwrap();
    let registry = ReservationStore::open(&registry_root).unwrap();
    registry
        .claim(identity.clone(), "server".into(), resource.clone())
        .unwrap();
    fs::write(root.join("run.json"), serde_json::to_vec(&record).unwrap()).unwrap();
    let mut store = RunStore::open_local_workspace(temp.path(), &id).unwrap();
    store
        .record_server_resources(std::slice::from_ref(&resource))
        .unwrap();
    assert_eq!(
        run_json(&store)["server_resources"],
        record["server_resources"]
    );
    store.release_server_resources().unwrap();
    assert!(
        registry
            .continue_owner(&resource, &identity, "server")
            .is_err()
    );
}
