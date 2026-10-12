use serde_json::Value;
use v8_ci::{config::RedactionSet, domain::AppExitCode, run_store::RunStore};

fn clean(root: &std::path::Path, dry_run: bool) -> std::process::Output {
    let mut command = assert_cmd::Command::cargo_bin("v8-ci").unwrap();
    command
        .current_dir(root)
        .args(["clean", "--json", "--older-than", "1ms"]);
    if dry_run {
        command.arg("--dry-run");
    }
    command.output().unwrap()
}

#[test]
fn preview_is_complete_only_after_full_scan() {
    let root = tempfile::tempdir().unwrap();
    let output = clean(root.path(), true);
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let report: Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(report["protocol"], 1);
    assert_eq!(report["command"], "clean");
    assert_eq!(report["dry_run"], true);
    assert_eq!(report["complete"], true);
    assert_eq!(report["counters"]["failed"], 0);
    assert_eq!(report["actions"], serde_json::json!([]));
    assert!(std::path::Path::new(report["roots"][0]["path"].as_str().unwrap()).is_absolute());
    assert!(!root.path().join("build").exists());
    // A corrupt run makes the scan incomplete even when directory enumeration
    // succeeds; the report remains machine-readable on infrastructure failure.
    let invalid = root
        .path()
        .join("build/v8-ci")
        .join(uuid::Uuid::new_v4().to_string());
    std::fs::create_dir_all(&invalid).unwrap();
    std::fs::write(invalid.join("run.json"), "broken").unwrap();
    let output = clean(root.path(), true);
    assert_eq!(output.status.code(), Some(3));
    let report: Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(report["complete"], false);
    assert!(report["counters"]["failed"].as_u64().unwrap() > 0);
    assert!(report["counters"]["candidate_size_bytes"].is_null());
    assert!(!report["diagnostics"].as_array().unwrap().is_empty());
    assert!(invalid.exists());
}

#[test]
fn execution_rechecks_new_active_run() {
    let root = tempfile::tempdir().unwrap();
    let build = root.path().join("build");
    let mut old = RunStore::create(&build, RedactionSet::default()).unwrap();
    let old_root = old.root().to_owned();
    old.finish(AppExitCode::Success, false).unwrap();
    drop(old);
    std::thread::sleep(std::time::Duration::from_millis(5));
    let output = clean(root.path(), true);
    assert!(output.status.success());
    let report: Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(report["actions"].as_array().unwrap().len(), 1);
    assert_eq!(report["actions"][0]["outcome"], "would-remove");
    assert_eq!(
        std::path::Path::new(report["actions"][0]["path"].as_str().unwrap()),
        old_root
    );
    assert!(report["actions"][0]["size_bytes"].is_u64());
    assert!(old_root.exists());
    let active = RunStore::create(&build, RedactionSet::default()).unwrap();
    let active_root = active.root().to_owned();
    let output = clean(root.path(), false);
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let report: Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(report["complete"], true);
    assert_eq!(report["counters"]["deleted"], 1);
    assert!(!old_root.exists());
    assert!(active_root.exists());
    drop(active);
}

#[test]
fn json_conflicts_with_events() {
    for flag in ["--gui-events", "--gui-control"] {
        for args in [vec![flag, "clean", "--json"], vec!["clean", "--json", flag]] {
            let output = assert_cmd::Command::cargo_bin("v8-ci")
                .unwrap()
                .args(args)
                .output()
                .unwrap();
            assert_eq!(output.status.code(), Some(2));
            assert!(output.stdout.is_empty());
            assert!(String::from_utf8_lossy(&output.stderr).contains("--json"));
        }
    }
}

#[test]
fn partial_root_scan_keeps_json_report() {
    let root = tempfile::tempdir().unwrap();
    let good = root.path().join("good");
    let bad = root.path().join("bad");
    std::fs::create_dir(&good).unwrap();
    std::fs::write(&bad, "ordinary file").unwrap();
    let slash = |path: &std::path::Path| path.to_string_lossy().replace('\\', "/");
    std::fs::write(root.path().join("policy.yaml"), format!(
        "continuation:\n  managed_state_roots: {{ a: '{}', z: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n",
        slash(&good), slash(&bad), slash(&root.path().join("exports")), slash(&root.path().join("locks")), slash(&root.path().join("tools")),
    )).unwrap();
    let output = assert_cmd::Command::cargo_bin("v8-ci")
        .unwrap()
        .current_dir(root.path())
        .args(["--policy", "policy.yaml", "clean", "--json", "--dry-run"])
        .output()
        .unwrap();
    assert_eq!(output.status.code(), Some(3));
    let report: Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(report["complete"], false);
    assert_eq!(report["roots"].as_array().unwrap().len(), 3);
    assert_eq!(report["counters"]["failed"], 1);
    assert_eq!(report["diagnostics"].as_array().unwrap().len(), 1);
    assert_eq!(std::fs::read(&bad).unwrap(), b"ordinary file");
    assert!(good.is_dir());
}
#[test]
fn exact_clean_cli_local_keeps_json_contract_and_ignores_age() {
    let root = tempfile::tempdir().unwrap();
    let mut target = RunStore::create(&root.path().join("build"), RedactionSet::default()).unwrap();
    target.finish(AppExitCode::Success, false).unwrap();
    let path = target.root().to_owned();
    let id = path.file_name().unwrap().to_str().unwrap().to_owned();
    drop(target);
    let corrupt = path
        .parent()
        .unwrap()
        .join(uuid::Uuid::new_v4().to_string());
    std::fs::create_dir(&corrupt).unwrap();
    std::fs::write(corrupt.join("run.json"), b"broken").unwrap();
    for preview in [true, false] {
        let mut command = assert_cmd::Command::cargo_bin("v8-ci").unwrap();
        command.current_dir(root.path()).args([
            "clean",
            "--json",
            "--older-than",
            "999999h",
            "--run-id",
            &id,
            "--local",
        ]);
        if preview {
            command.arg("--dry-run");
        }
        let output = command.output().unwrap();
        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
        let report: Value = serde_json::from_slice(&output.stdout).unwrap();
        assert_eq!(report["protocol"], 1);
        assert_eq!(report["complete"], true);
        assert_eq!(report["roots"].as_array().unwrap().len(), 1);
        assert_eq!(report["roots"][0]["root_id"], "local");
        assert_eq!(report["actions"].as_array().unwrap().len(), 1);
        assert_eq!(report["actions"][0]["run_id"], id);
        assert_eq!(
            report["actions"][0]["outcome"],
            if preview { "would-remove" } else { "removed" }
        );
        assert_eq!(path.exists(), preview);
        assert!(corrupt.exists());
    }
}
