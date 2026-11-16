use v8_ci::gui_protocol::{GuiEvent, GuiEventWriter, parse_control};

#[test]
fn sonar_validation_checks_its_docker_identity_without_1c_executor() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path();
    std::fs::write(
        root.join("sonar-project.properties"),
        "sonar.projectKey=test\n",
    )
    .unwrap();
    std::fs::write(root.join("v8ci.yaml"), format!("version: 2\nexecutor: {{type: docker, image: missing-1c-image}}\ndefault_pipeline: scan\npipelines: {{scan: [sonar.scan]}}\nsonar:\n  server_url: http://sonar:9000\n  scanner:\n    image: scanner@sha256:{}\n", "a".repeat(64))).unwrap();
    std::fs::write(
        root.join("policy.yaml"),
        serde_json::json!({
            "mount_roots": [root], "allowed_env": ["SONAR_TOKEN"]
        })
        .to_string(),
    )
    .unwrap();
    let output = assert_cmd::Command::new(assert_cmd::cargo::cargo_bin!("v8-ci"))
        .args([
            "--config",
            root.join("v8ci.yaml").to_str().unwrap(),
            "--policy",
            root.join("policy.yaml").to_str().unwrap(),
            "validate",
            "--sonar-docker-context",
            "scanner-only",
            "--expected-sonar-docker-image-id",
            "sha256:expected",
        ])
        .env("SONAR_TOKEN", "private-test-token")
        // A real executable that cannot answer Docker probes; never contacts a daemon.
        .env("V8_CI_DOCKER", assert_cmd::cargo::cargo_bin!("v8-ci"))
        .env("V8_CI_RUNNER", root.join("missing-runner"))
        .output()
        .unwrap();
    assert!(
        !output.status.success(),
        "scanner Docker validation was skipped"
    );
    let diagnostic = String::from_utf8_lossy(&output.stderr);
    assert!(diagnostic.contains("Docker"), "{diagnostic}");
    assert!(!diagnostic.contains("private-test-token"));
    assert!(!root.join("build").exists());
}

#[test]
fn sonar_gitlab_early_config_failure_clears_old_job_reports() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path();
    std::fs::create_dir_all(root.join("build/sonar")).unwrap();
    std::fs::write(
        root.join("build/sonar/annotations.json"),
        "old successful link",
    )
    .unwrap();
    std::fs::write(root.join("build/sonar/sonar.env"), "old successful link").unwrap();
    std::fs::write(root.join("v8ci.yaml"), "invalid: [yaml").unwrap();
    let output = assert_cmd::Command::new(assert_cmd::cargo::cargo_bin!("v8-ci"))
        .args(["--config", root.join("v8ci.yaml").to_str().unwrap(), "run"])
        .env("GITLAB_CI", "true")
        .env("CI_PROJECT_DIR", root)
        .env_remove("V8_CI_POLICY")
        .output()
        .unwrap();
    assert!(!output.status.success());
    assert!(!root.join("build/sonar/annotations.json").exists());
    assert!(!root.join("build/sonar/sonar.env").exists());
}

#[test]
fn protocol_one_roundtrip() {
    let event = GuiEvent::run_started("9f7c63e6-1838-42f7-8db5-cd52b040301a", "C:/runs/example");
    let mut bytes = Vec::new();
    GuiEventWriter::new(&mut bytes).emit(&event).unwrap();
    assert_eq!(bytes.last(), Some(&b'\n'));
    let value: serde_json::Value = serde_json::from_slice(&bytes).unwrap();
    assert_eq!(value["protocol"], 1);
    assert_eq!(value["event"], "run-started");
    assert_eq!(value["run_root"], "C:/runs/example");
    assert_eq!(serde_json::from_value::<GuiEvent>(value).unwrap(), event);
}

#[test]
fn reject_unknown_control_protocol() {
    assert!(parse_control(r#"{"protocol":2,"command":"cancel"}"#).is_err());
    assert!(parse_control(r#"{"protocol":1,"command":"cancel","future":true}"#).is_ok());
    assert!(parse_control(r#"{"protocol":1,"command":"delete"}"#).is_err());
    let error = parse_control("a-private-password").unwrap_err();
    assert!(!error.contains("a-private-password"));
}

#[test]
fn invocation_finished_without_store_omits_run_id() {
    let value = serde_json::to_value(GuiEvent::invocation_finished(130, None)).unwrap();
    assert_eq!(value["exit_code"], 130);
    assert_eq!(value["event"], "invocation-finished");
    assert!(value.get("run_id").is_none());
}

#[test]
fn gui_flags_are_global_and_visible() {
    use clap::{CommandFactory, Parser};
    let cli =
        v8_ci::cli::Cli::try_parse_from(["v8-ci", "validate", "--gui-events", "--gui-control"])
            .unwrap();
    assert!(cli.gui_events && cli.gui_control);
    let help = v8_ci::cli::Cli::command().render_long_help().to_string();
    assert!(help.contains("--gui-events") && help.contains("--gui-control"));
}

#[tokio::test]
async fn stdin_eof_does_not_cancel() {
    let token = tokio_util::sync::CancellationToken::new();
    v8_ci::gui_protocol::read_gui_control(std::io::Cursor::new(b""), token.clone()).await;
    assert!(!token.is_cancelled());
}

#[tokio::test]
async fn cancel_is_process_scoped() {
    let target = tokio_util::sync::CancellationToken::new();
    let neighbor = tokio_util::sync::CancellationToken::new();
    let messages = b"{\"protocol\":2,\"command\":\"cancel\"}\n{\"protocol\":1,\"command\":\"cancel\"}\n{\"protocol\":1,\"command\":\"cancel\"}\n";
    v8_ci::gui_protocol::read_gui_control(std::io::Cursor::new(messages), target.clone()).await;
    assert!(target.is_cancelled());
    assert!(!neighbor.is_cancelled());
}

#[tokio::test]
async fn cancel_before_store_has_no_run_id() {
    use clap::Parser;
    let root = tempfile::tempdir().unwrap();
    let config = root.path().join("missing.yaml");
    let cli = v8_ci::cli::Cli::try_parse_from([
        "v8-ci",
        "--config",
        config.to_str().unwrap(),
        "--gui-events",
        "run",
        "ci",
    ])
    .unwrap();
    let token = tokio_util::sync::CancellationToken::new();
    token.cancel();
    let result = v8_ci::run_cli_with_cancellation(cli, token).await;
    assert_eq!(
        result.unwrap_err().exit_code(),
        v8_ci::domain::AppExitCode::Cancelled
    );
    assert!(!root.path().join("build").exists());
}

#[test]
fn error_before_store_emits_only_finished_json() {
    let output = assert_cmd::Command::cargo_bin("v8-ci")
        .unwrap()
        .args([
            "--config",
            "nonexistent-gui-fixture.yaml",
            "--gui-events",
            "run",
            "ci",
        ])
        .output()
        .unwrap();
    assert_eq!(output.status.code(), Some(2));
    let text = std::str::from_utf8(&output.stdout).unwrap();
    let events = text
        .lines()
        .map(|line| serde_json::from_str::<serde_json::Value>(line).unwrap())
        .collect::<Vec<_>>();
    assert_eq!(events.len(), 1);
    assert_eq!(events[0]["event"], "invocation-finished");
    assert_eq!(events[0]["exit_code"], 2);
    assert!(events[0].get("run_id").is_none());
}

fn slow_fixture(root: &std::path::Path) -> std::path::PathBuf {
    std::fs::write(root.join("seed.1CD"), b"seed").unwrap();
    std::fs::write(
        root.join("v8project.yaml"),
        "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\n",
    )
    .unwrap();
    std::fs::write(root.join("v8ci.yaml"), "version: 1\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: seed.1CD\n  user: Admin\npipelines:\n  ci:\n    - v8.prepare\n").unwrap();
    let source = root.join("slow.rs");
    std::fs::write(&source, include_str!("fixtures/gui/fake-slow-runner.rs")).unwrap();
    let executable = root.join(if cfg!(windows) { "slow.exe" } else { "slow" });
    assert!(
        std::process::Command::new("rustc")
            .args(["--edition=2024", "-o"])
            .arg(&executable)
            .arg(&source)
            .status()
            .unwrap()
            .success()
    );
    executable
}

fn spawn_controlled(
    root: &std::path::Path,
    runner: &std::path::Path,
    command: &str,
) -> std::process::Child {
    std::process::Command::new(assert_cmd::cargo::cargo_bin("v8-ci"))
        .current_dir(root)
        .env("V8_CI_RUNNER", runner)
        .args(["--gui-events", "--gui-control", command])
        .stdin(std::process::Stdio::piped())
        .stdout(std::process::Stdio::piped())
        .stderr(std::process::Stdio::piped())
        .spawn()
        .unwrap()
}

fn await_ready(runner: &std::path::Path, child: &mut std::process::Child) {
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(15);
    while !runner.with_extension("ready").exists() {
        if let Some(status) = child.try_wait().unwrap() {
            use std::io::Read;
            let mut diagnostic = String::new();
            child
                .stderr
                .take()
                .unwrap()
                .read_to_string(&mut diagnostic)
                .unwrap();
            panic!("CLI exited before probe: {status}; {diagnostic}");
        }
        assert!(std::time::Instant::now() < deadline, "runner probe timeout");
        std::thread::sleep(std::time::Duration::from_millis(20));
    }
}

fn bounded_output(mut child: std::process::Child) -> std::process::Output {
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(15);
    while child.try_wait().unwrap().is_none() {
        if std::time::Instant::now() >= deadline {
            child.kill().unwrap();
            panic!("CLI did not finish (including with its stdin pipe still open)");
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    }
    child.wait_with_output().unwrap()
}

#[test]
fn two_real_cli_processes_cancel_independently_before_store() {
    use std::io::Write;
    let first_root = tempfile::tempdir().unwrap();
    let second_root = tempfile::tempdir().unwrap();
    let first_runner = slow_fixture(first_root.path());
    let second_runner = slow_fixture(second_root.path());
    let mut first = spawn_controlled(first_root.path(), &first_runner, "validate");
    let mut second = spawn_controlled(second_root.path(), &second_runner, "validate");
    await_ready(&first_runner, &mut first);
    await_ready(&second_runner, &mut second);
    // Malformed, oversized and unsupported messages never echo their input,
    // and the next well-formed line remains usable.
    let private = "private-canary-do-not-log";
    let mut input = format!(
        "{{\"protocol\":2,\"command\":\"{private}\"}}\n{}\n",
        private.repeat(300)
    );
    input.push_str("{\"protocol\":1,\"command\":\"cancel\"}\n");
    first
        .stdin
        .as_mut()
        .unwrap()
        .write_all(input.as_bytes())
        .unwrap();
    let output = bounded_output(first);
    assert!(!String::from_utf8_lossy(&output.stderr).contains(private));
    assert_eq!(
        output.status.code(),
        Some(130),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let events = String::from_utf8(output.stdout)
        .unwrap()
        .lines()
        .map(|line| serde_json::from_str::<GuiEvent>(line).unwrap())
        .collect::<Vec<_>>();
    assert_eq!(events.len(), 1);
    assert!(events.iter().all(|event| event.run_id().is_none()));
    assert!(!first_root.path().join("build").exists());
    assert!(second.try_wait().unwrap().is_none());
    // Closing the neighboring input is not a cancellation request.
    drop(second.stdin.take());
    std::thread::sleep(std::time::Duration::from_millis(100));
    assert!(second.try_wait().unwrap().is_none());
    std::fs::write(second_runner.with_extension("release"), b"release").unwrap();
    let output = bounded_output(second);
    assert_ne!(output.status.code(), Some(130));
}

#[test]
fn real_run_emits_absolute_store_before_cancellation() {
    use std::io::Write;
    let root = tempfile::tempdir().unwrap();
    let runner = slow_fixture(root.path());
    let mut child = spawn_controlled(root.path(), &runner, "run");
    await_ready(&runner, &mut child);
    child
        .stdin
        .as_mut()
        .unwrap()
        .write_all(b"{\"protocol\":1,\"command\":\"cancel\"}\n")
        .unwrap();
    let output = bounded_output(child);
    assert_eq!(
        output.status.code(),
        Some(130),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let events = String::from_utf8(output.stdout)
        .unwrap()
        .lines()
        .map(|line| serde_json::from_str::<serde_json::Value>(line).unwrap())
        .collect::<Vec<_>>();
    assert_eq!(events.len(), 2);
    assert_eq!(events[0]["event"], "run-started");
    let path = std::path::Path::new(events[0]["run_root"].as_str().unwrap());
    assert!(path.is_absolute() && path.exists());
    assert_eq!(events[1]["event"], "invocation-finished");
    assert_eq!(events[0]["run_id"], events[1]["run_id"]);
    let stored: serde_json::Value =
        serde_json::from_slice(&std::fs::read(path.join("run.json")).unwrap()).unwrap();
    assert_eq!(stored["lifecycle"]["phase"], "terminal");
    assert_eq!(stored["lifecycle"]["exit"], "cancelled");
}

#[test]
fn managed_bootstrap_cancel_keeps_130_and_real_run_identity() {
    use std::io::Write;
    let root = tempfile::tempdir().unwrap();
    let runner = slow_fixture(root.path());
    std::fs::write(root.path().join("v8ci.yaml"), "version: 2\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: seed.1CD\ncleanup:\n  enabled: true\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - v8.cleanup\n").unwrap();
    for name in ["state", "exports", "locks"] {
        std::fs::create_dir(root.path().join(name)).unwrap();
    }
    // The checkout may grant broad write access; managed binaries require a
    // trusted directory with the user's private temp-directory ACL.
    std::fs::create_dir(root.path().join("tools")).unwrap();
    let cli = root
        .path()
        .join("tools")
        .join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
    std::fs::copy(assert_cmd::cargo::cargo_bin("v8-ci"), &cli).unwrap();
    let slash = |path: &std::path::Path| path.to_string_lossy().replace('\\', "/");
    std::fs::write(root.path().join("policy.yaml"), format!(
        "continuation:\n  managed_state_roots: {{ default: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n",
        slash(&root.path().join("state")), slash(&root.path().join("exports")), slash(&root.path().join("locks")), slash(cli.parent().unwrap())
    )).unwrap();
    std::fs::write(root.path().join("context.json"), serde_json::to_vec(&serde_json::json!({
        "provider":"gitflic", "project":"https://gitflic.ru/company/gui-fixture", "pipeline_id":"42", "pipeline_number":"42", "logical_job_name":"test", "commit_sha":"0123456789abcdef", "ref_name":"develop", "ref_kind":"branch", "source":"push", "actor":"tester", "pipeline_url":"https://gitflic.ru/company/gui-fixture/pipeline/42"
    })).unwrap()).unwrap();
    let mut child = std::process::Command::new(cli)
        .current_dir(root.path())
        .env("V8_CI_RUNNER", &runner)
        .args([
            "--gui-events",
            "--gui-control",
            "--policy",
            "policy.yaml",
            "run",
            "ci",
            "--through",
            "v8.prepare",
            "--context",
            "context.json",
            "--handoff-out",
            "exports/handoff",
        ])
        .stdin(std::process::Stdio::piped())
        .stdout(std::process::Stdio::piped())
        .stderr(std::process::Stdio::piped())
        .spawn()
        .unwrap();
    await_ready(&runner, &mut child);
    child
        .stdin
        .as_mut()
        .unwrap()
        .write_all(b"{\"protocol\":1,\"command\":\"cancel\"}\n")
        .unwrap();
    let output = bounded_output(child);
    assert_eq!(
        output.status.code(),
        Some(130),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let events = String::from_utf8(output.stdout)
        .unwrap()
        .lines()
        .map(|line| serde_json::from_str::<serde_json::Value>(line).unwrap())
        .collect::<Vec<_>>();
    assert_eq!(events.len(), 2);
    assert_eq!(events[0]["event"], "run-started");
    assert_eq!(events[0]["run_id"], events[1]["run_id"]);
    assert_eq!(events[1]["exit_code"], 130);
    assert!(!root.path().join("exports/handoff").exists());
}
