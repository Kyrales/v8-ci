use assert_cmd::Command;

#[test]
fn exposes_three_commands() {
    for name in ["validate", "plan", "run"] {
        Command::cargo_bin("v8-ci")
            .unwrap()
            .arg(name)
            .arg("--help")
            .assert()
            .success();
    }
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
