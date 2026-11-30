use tempfile::tempdir;
use v8_ci::config::RedactionSet;
use v8_ci::domain::AppExitCode;
use v8_ci::executor::DockerIdentity;
use v8_ci::executor::docker_prepare::{PrepareWorkspaceRecord, PrepareWorkspaceState};
use v8_ci::executor::docker_prepare::{should_use_workspace, snapshot_inventory};
use v8_ci::run_store::RunStore;

#[test]
fn docker_prepare_scope_matrix() {
    for windows in [false, true] {
        for docker in [false, true] {
            for file in [false, true] {
                assert_eq!(
                    should_use_workspace(windows, docker, file),
                    windows && docker && file
                );
            }
        }
    }
}

#[test]
fn docker_prepare_preserves_dirty_and_untracked_inputs() {
    let temp = tempdir().unwrap();
    std::fs::create_dir_all(temp.path().join("build/source")).unwrap();
    std::fs::create_dir_all(temp.path().join(".git")).unwrap();
    std::fs::create_dir_all(temp.path().join("build/run")).unwrap();
    std::fs::write(temp.path().join("изменён.txt"), "новые данные").unwrap();
    std::fs::write(temp.path().join("build/source/untracked.bsl"), "code").unwrap();
    std::fs::write(temp.path().join(".git/config"), "private").unwrap();
    std::fs::write(temp.path().join("build/run/output.log"), "old").unwrap();
    let files = snapshot_inventory(temp.path(), &[temp.path().join("build/run")]).unwrap();
    assert_eq!(files.len(), 2);
    assert!(files.contains_key("изменён.txt"));
    assert!(files.contains_key("build/source/untracked.bsl"));
}

#[test]
fn docker_prepare_host_edits_do_not_change_frozen_yaml() {
    use std::sync::Arc;
    use v8_ci::runner::{
        AssignedInfobase, EffectiveConfigBuilder, FrozenProjectLayers, ProjectSourceLayout,
    };
    let temp = tempdir().unwrap();
    let primary = temp.path().join("v8project.yaml");
    std::fs::write(
        &primary,
        "name: changed\nformat: EDT\nsource-set: [{name: main, type: CONFIGURATION, path: edt}]\n",
    )
    .unwrap();
    std::fs::write(temp.path().join("v8project.local.yaml"), "name: late\n").unwrap();
    let layers = Arc::new(FrozenProjectLayers {
        primary: primary.clone(),
        primary_yaml: b"name: snapshot\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: src/cf}]\n".to_vec(),
        local_yaml: None,
    });
    let config = EffectiveConfigBuilder::for_step(
        &primary,
        temp.path().join("step"),
        AssignedInfobase::File {
            database: temp.path().join("1Cv8.1CD"),
        },
    )
    .with_frozen_layers(layers)
    .build_with_mapper(|path| camino::Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
    .unwrap();
    let value = std::fs::read_to_string(config.path()).unwrap();
    assert!(value.contains("snapshot"));
    assert!(!value.contains("late"));
    assert!(!value.contains("changed"));
    // make.cf resolves its matrix from this effective file, after the live
    // project has already diverged. Paths and format must use the same bytes.
    let effective_layout = ProjectSourceLayout::read(config.path()).unwrap();
    assert_eq!(
        effective_layout.format,
        v8_ci::infobase::bsp::SourceFormat::Designer
    );
    assert_eq!(
        effective_layout.configuration_path,
        temp.path().join("src/cf")
    );
    assert_eq!(
        ProjectSourceLayout::read(&primary).unwrap().format,
        v8_ci::infobase::bsp::SourceFormat::Edt
    );
}

#[cfg(windows)]
#[test]
fn docker_prepare_rejects_link_escape() {
    let temp = tempdir().unwrap();
    let source = temp.path().join("project");
    let outside = temp.path().join("outside");
    std::fs::create_dir(&source).unwrap();
    std::fs::create_dir(&outside).unwrap();
    std::fs::write(outside.join("private.txt"), "private").unwrap();
    let junction = source.join("escape");
    let result = std::process::Command::new("cmd")
        .args(["/c", "mklink", "/J"])
        .arg(&junction)
        .arg(&outside)
        .output()
        .unwrap();
    assert!(result.status.success());
    assert!(snapshot_inventory(&source, &[]).is_err());
}

#[test]
fn pending_workspace_freezes_run_duration_on_failure() {
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store
        .write_prepare_workspace(PrepareWorkspaceRecord::intent(
            "test-run",
            1,
            DockerIdentity {
                context: "desktop-linux".into(),
                endpoint: "npipe:////./pipe/dockerDesktopLinuxEngine".into(),
                image_id: "sha256:test".into(),
            },
        ))
        .unwrap();
    std::thread::sleep(std::time::Duration::from_millis(10));
    store
        .finish_with_retention(AppExitCode::Infra, true)
        .unwrap();
    let read = || {
        serde_json::from_slice::<serde_json::Value>(
            &std::fs::read(store.root().join("run.json")).unwrap(),
        )
        .unwrap()
    };
    let first = read()["duration_ms"].as_u64().unwrap();
    assert!(first > 0);
    std::thread::sleep(std::time::Duration::from_millis(10));
    store
        .finish_with_retention(AppExitCode::Infra, true)
        .unwrap();
    let record: serde_json::Value =
        serde_json::from_slice(&std::fs::read(store.root().join("run.json")).unwrap()).unwrap();
    assert_eq!(record["duration_ms"].as_u64(), Some(first));
}

#[test]
fn docker_prepare_terminalizing_retention_preserves_workspace() {
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let record = PrepareWorkspaceRecord::intent(
        "test-run",
        1,
        DockerIdentity {
            context: "desktop-linux".into(),
            endpoint: "npipe:////./pipe/dockerDesktopLinuxEngine".into(),
            image_id: "sha256:test".into(),
        },
    );
    store.write_prepare_workspace(record).unwrap();
    let root = store.root().to_path_buf();
    drop(store);
    let path = root.join("run.json");
    let mut json: serde_json::Value =
        serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
    json["lifecycle"] = serde_json::json!({"phase":"terminalizing","requested":serde_json::to_value(AppExitCode::Success).unwrap(),"retain":true});
    std::fs::write(&path, serde_json::to_vec(&json).unwrap()).unwrap();
    let _ = RunStore::reconcile(temp.path()).unwrap();
    let recovered: serde_json::Value =
        serde_json::from_slice(&std::fs::read(path).unwrap()).unwrap();
    assert!(recovered["prepare_workspace"].is_object());
    assert_eq!(recovered["lifecycle"]["phase"], "cleanup-pending");
}

#[test]
fn old_run_without_workspace_hydrates() {
    let temp = tempdir().unwrap();
    let store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    assert!(store.prepare_workspace().is_none());
}

#[test]
fn local_workspace_recovery_requires_exclusive_lease_and_matching_run() {
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let id = store
        .root()
        .file_name()
        .unwrap()
        .to_str()
        .unwrap()
        .to_owned();
    let mut record = PrepareWorkspaceRecord::intent(
        &id,
        1,
        DockerIdentity {
            context: "desktop-linux".into(),
            endpoint: "npipe:////./pipe/dockerDesktopLinuxEngine".into(),
            image_id: "sha256:test".into(),
        },
    );
    store.write_prepare_workspace(record.clone()).unwrap();
    assert!(RunStore::open_local_workspace(temp.path(), &id).is_err());
    drop(store);
    let recovered = RunStore::open_local_workspace(temp.path(), &id).unwrap();
    assert_eq!(recovered.prepare_workspace().unwrap().run_id, id);
    assert!(RunStore::open_local_workspace(temp.path(), &id).is_err());
    drop(recovered);
    assert!(RunStore::open_local_workspace(temp.path(), "../escape").is_err());
    record.run_id = "other-run".into();
    let path = temp.path().join("v8-ci").join(&id).join("run.json");
    let mut json: serde_json::Value =
        serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
    json["prepare_workspace"] = serde_json::to_value(record).unwrap();
    std::fs::write(path, serde_json::to_vec(&json).unwrap()).unwrap();
    assert!(RunStore::open_local_workspace(temp.path(), &id).is_err());
}

#[test]
fn docker_prepare_finish_cannot_clear_pending_workspace() {
    for retain in [false, true] {
        let temp = tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let record = PrepareWorkspaceRecord::intent(
            "test-run",
            1,
            DockerIdentity {
                context: "desktop-linux".into(),
                endpoint: "npipe:////./pipe/dockerDesktopLinuxEngine".into(),
                image_id: "sha256:test".into(),
            },
        );
        store.write_prepare_workspace(record.clone()).unwrap();
        assert_eq!(
            store
                .finish_with_retention(AppExitCode::Success, retain)
                .unwrap(),
            AppExitCode::Infra
        );
        assert_eq!(store.lifecycle_name(), "cleanup-pending");
        let mut removed = record;
        removed.state = PrepareWorkspaceState::Removed;
        store.write_prepare_workspace(removed).unwrap();
        assert_eq!(
            store
                .finish_with_retention(AppExitCode::Success, retain)
                .unwrap(),
            AppExitCode::Success
        );
    }
}
