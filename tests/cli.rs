use assert_cmd::Command;

#[test]
fn exposes_public_commands() {
    for name in ["validate", "plan", "run", "continue", "cleanup"] {
        Command::cargo_bin("v8-ci")
            .unwrap()
            .arg(name)
            .arg("--help")
            .assert()
            .success();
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
fn run_requires_pipeline_without_default_config() {
    Command::cargo_bin("v8-ci")
        .unwrap()
        .arg("run")
        .assert()
        .failure()
        .code(2);
}
