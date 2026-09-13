use assert_cmd::Command;

#[test]
fn exposes_public_commands() {
    for name in ["validate", "plan", "run", "continue", "cleanup", "clean"] {
        Command::cargo_bin("v8-ci")
            .unwrap()
            .arg(name)
            .arg("--help")
            .assert()
            .success();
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
