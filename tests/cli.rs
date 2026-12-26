use assert_cmd::Command;

#[test]
fn exposes_public_commands() {
    for name in [
        "validate",
        "plan",
        "run",
        "continue",
        "cleanup",
        "clean",
        "reconcile-allure",
        "allure-project-journal",
    ] {
        Command::cargo_bin("v8-ci")
            .unwrap()
            .arg(name)
            .arg("--help")
            .assert()
            .success();
    }
}

#[test]
fn operator_reconciles_only_the_exact_allure_project_request() {
    use std::{fs, time::Duration};
    use uuid::Uuid;
    use v8_ci::infobase::lock::{DatabaseLockKey, LockOwner, acquire};

    let temp = tempfile::tempdir().unwrap();
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(temp.path(), fs::Permissions::from_mode(0o2770)).unwrap();
    }
    let policy = temp.path().join("policy.yaml");
    let root = temp.path().to_string_lossy().replace('\\', "/");
    let endpoint = "http://127.0.0.1:9/";
    fs::write(&policy, format!("allure_recovery:\n  service_url: '{endpoint}'\n  projects_root: '{root}'\n  lock_root: '{root}'\n")).unwrap();
    let key = DatabaseLockKey::new("allure", "ci-project").unwrap();
    let owner = Uuid::new_v4();
    let operation = Uuid::new_v4();
    let lease = acquire(
        temp.path(),
        &key,
        &LockOwner {
            run_id: "test".into(),
            host: "test".into(),
        },
        Duration::from_secs(1),
    )
    .unwrap();
    use sha2::{Digest, Sha256};
    let scope = format!("{:x}", Sha256::digest(format!("{endpoint}\nci-project")));
    let entry = serde_json::json!({scope: {"last_applied":null,"pending":{
        operation.to_string(): {"owner": owner, "phase":"delete-project","managed":false}
    }}});
    lease.mark_dirty(&entry.to_string()).unwrap();
    drop(lease);
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        for suffix in ["lock", "owner.json", "dirty"] {
            fs::set_permissions(
                temp.path().join(format!("{}.{suffix}", key.file_name())),
                fs::Permissions::from_mode(0o660),
            )
            .unwrap();
        }
    }
    let command = || {
        let mut command = Command::cargo_bin("v8-ci").unwrap();
        command.arg("--policy").arg(&policy).args([
            "allure-project-journal",
            "--project",
            "ci-project",
        ]);
        command
    };
    let list = || {
        let output = command().arg("list").assert().success();
        serde_json::from_slice::<serde_json::Value>(&output.get_output().stdout).unwrap()
    };
    let resolve = |phase: &str, outcome: &str| {
        command()
            .args([
                "resolve",
                "--owner",
                &owner.to_string(),
                "--operation",
                &operation.to_string(),
                "--phase",
                phase,
                "--outcome",
                outcome,
            ])
            .assert()
    };
    assert_eq!(list()[0]["operation"], operation.to_string());
    resolve("clean-results", "applied").failure();
    resolve("delete-project", "unknown").success();
    assert_eq!(list()[0]["kind"], "project");
    resolve("delete-project", "applied").success();
    assert_eq!(list(), serde_json::json!([]));
}

#[test]
fn exact_selector_conflicts_with_segment_and_continuation_flags() {
    for args in [
        vec!["plan", "ci", "--only-stage", "v8.prepare", "--catalog-only"],
        vec![
            "run",
            "ci",
            "--only-stage",
            "v8.prepare",
            "--through",
            "v8.prepare",
            "--handoff-out",
            "out.json",
        ],
        vec![
            "run",
            "ci",
            "--only-stage",
            "v8.prepare",
            "--before",
            "report.publish",
            "--handoff-out",
            "out.json",
        ],
        vec![
            "validate",
            "--only-stage",
            "v8.prepare",
            "--staged",
            "--through",
            "v8.prepare",
        ],
        vec![
            "continue",
            "--only-stage",
            "v8.prepare",
            "--through",
            "report.publish",
        ],
    ] {
        Command::cargo_bin("v8-ci")
            .unwrap()
            .args(args)
            .assert()
            .failure()
            .code(2);
    }
}

#[test]
fn clean_exposes_safe_defaults_and_admin_options() {
    let output = Command::cargo_bin("v8-ci")
        .unwrap()
        .args(["clean", "--help"])
        .output()
        .expect("clean help");
    assert!(output.status.success());
    let help = String::from_utf8_lossy(&output.stdout);
    for expected in ["--older-than", "24h", "--root-id", "--dry-run"] {
        assert!(help.contains(expected), "missing {expected} in {help}");
    }
}

#[test]
fn clean_rejects_zero_or_unsupported_duration() {
    for value in ["0h", "1d", "forever"] {
        Command::cargo_bin("v8-ci")
            .unwrap()
            .args(["clean", "--older-than", value])
            .assert()
            .failure()
            .code(2);
    }
}

#[test]
fn cleanup_accepts_only_run_id_and_optional_root_id() {
    Command::cargo_bin("v8-ci")
        .unwrap()
        .args(["cleanup", "--run-id", "not-a-uuid", "--root-id", "default"])
        .assert()
        .failure();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .args(["cleanup", "--root", "C:/tmp"])
        .assert()
        .failure()
        .code(2);
}

#[test]
fn segmented_run_requires_context_through_and_handoff_out_as_a_group() {
    Command::cargo_bin("v8-ci")
        .unwrap()
        .args(["run", "ci", "--through", "v8.prepare"])
        .assert()
        .failure()
        .code(2);
    Command::cargo_bin("v8-ci")
        .unwrap()
        .args([
            "run",
            "ci",
            "--through",
            "v8.prepare",
            "--context",
            "context.json",
            "--handoff-out",
            "handoff",
        ])
        .assert()
        .failure();
}

#[test]
fn before_requires_staged_handoff_and_conflicts_with_through() {
    for args in [
        vec!["run", "ci", "--before", "report.publish"],
        vec![
            "run",
            "ci",
            "--before",
            "report.publish",
            "--through",
            "v8.prepare",
            "--handoff-out",
            "handoff",
        ],
        vec!["validate", "--before", "report.publish"],
        vec![
            "validate",
            "--staged",
            "--before",
            "report.publish",
            "--through",
            "v8.prepare",
        ],
    ] {
        Command::cargo_bin("v8-ci")
            .unwrap()
            .args(args)
            .assert()
            .code(2);
    }
    for command in ["run", "validate"] {
        let output = Command::cargo_bin("v8-ci")
            .unwrap()
            .args([command, "--help"])
            .output()
            .unwrap();
        assert!(output.status.success());
        assert!(String::from_utf8_lossy(&output.stdout).contains("--before"));
    }
}

#[test]
fn continue_requires_handoff_except_for_cleanup_contract() {
    Command::cargo_bin("v8-ci")
        .unwrap()
        .args([
            "continue",
            "--context",
            "context.json",
            "--through",
            "report.publish",
        ])
        .assert()
        .failure();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .args(["continue", "--help"])
        .assert()
        .success();
}

#[test]
fn segmented_commands_accept_native_gitflic_context() {
    let run_help = Command::cargo_bin("v8-ci")
        .unwrap()
        .args(["run", "--help"])
        .output()
        .expect("run help");
    assert!(run_help.status.success());
    assert!(
        String::from_utf8_lossy(&run_help.stdout).contains("--ci-context"),
        "run help must expose native CI context"
    );
    let continue_help = Command::cargo_bin("v8-ci")
        .unwrap()
        .args(["continue", "--help"])
        .output()
        .expect("continue help");
    assert!(continue_help.status.success());
    assert!(
        String::from_utf8_lossy(&continue_help.stdout).contains("--ci-context"),
        "continue help must expose native CI context"
    );
}

#[test]
fn run_requires_pipeline_without_default_config() {
    Command::cargo_bin("v8-ci")
        .unwrap()
        .arg("run")
        .assert()
        .failure()
        .code(2);
}
#[test]
fn exact_clean_requires_a_valid_uuid_and_explicit_root() {
    let help = Command::cargo_bin("v8-ci")
        .unwrap()
        .args(["clean", "--help"])
        .output()
        .unwrap();
    assert!(String::from_utf8_lossy(&help.stdout).contains("--run-id"));
    assert!(String::from_utf8_lossy(&help.stdout).contains("--local"));
    for args in [
        vec!["clean", "--run-id", "59b2ace8-3308-48a3-8056-2c426fe7bd7b"],
        vec!["clean", "--run-id", "invalid", "--local"],
        vec!["clean", "--local"],
        vec![
            "clean",
            "--run-id",
            "59b2ace8-3308-48a3-8056-2c426fe7bd7b",
            "--local",
            "--root-id",
            "default",
        ],
    ] {
        Command::cargo_bin("v8-ci")
            .unwrap()
            .args(args)
            .assert()
            .failure()
            .code(2);
    }
}
#[test]
fn bulk_clean_local_root_still_requires_managed_policy() {
    let temp = tempfile::tempdir().unwrap();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .current_dir(temp.path())
        .args(["clean", "--root-id", "local", "--dry-run"])
        .assert()
        .failure()
        .code(2);
}

#[test]
fn cleanup_local_is_explicit_and_conflicts_with_managed_root() {
    use clap::Parser;
    let id = "59b2ace8-3308-48a3-8056-2c426fe7bd7b";
    assert!(
        v8_ci::cli::Cli::try_parse_from(["v8-ci", "cleanup", "--local", "--run-id", id]).is_ok()
    );
    assert!(
        v8_ci::cli::Cli::try_parse_from([
            "v8-ci",
            "cleanup",
            "--local",
            "--root-id",
            "root",
            "--run-id",
            id
        ])
        .is_err()
    );
}
