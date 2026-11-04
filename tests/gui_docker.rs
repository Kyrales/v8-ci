#[path = "fixtures/gui/tree_snapshot.rs"]
mod tree_snapshot;
use async_trait::async_trait;
use std::collections::VecDeque;
use std::path::Path;
use std::sync::Mutex;
use tokio_util::sync::CancellationToken;
use v8_ci::executor::{ExecutorError, resolve_docker_identity};
use v8_ci::process::{
    CapturedOutput, ProcessError, ProcessOutput, ProcessPort, ProcessRequest, ProcessStatus,
};

struct Port {
    results: Mutex<VecDeque<&'static str>>,
    requests: Mutex<Vec<ProcessRequest>>,
}

#[test]
fn real_staged_continue_keeps_image_after_retag_and_cleanup_rejects_endpoint_change() {
    let root = tempfile::tempdir().unwrap();
    for name in ["state", "exports", "locks", "tools"] {
        std::fs::create_dir(root.path().join(name)).unwrap();
    }
    std::fs::write(
        root.path().join("v8project.yaml"),
        "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\n",
    )
    .unwrap();
    std::fs::write(root.path().join("v8ci.yaml"), "version: 2\ndefault_pipeline: ci\nexecutor:\n  type: docker\n  image: fake-image\ninfobase:\n  type: file\n  seed: image:/seed/base.1cd\ncleanup:\n  enabled: true\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - report.publish\n    - v8.cleanup\n").unwrap();
    #[cfg(windows)]
    {
        // This test exercises daemon identity and handoff, independently of the
        // Windows file-volume protocol (covered by docker_prepare integration).
        let config = std::fs::read_to_string(root.path().join("v8ci.yaml")).unwrap();
        let locks = root
            .path()
            .join("locks/server")
            .to_string_lossy()
            .replace('\\', "/");
        let config = config.replace("  type: file\n  seed: image:/seed/base.1cd", &format!(
            "  type: server\n  seed: image:/seed/base.dt\n  server: cluster.example\n  user: Admin\n  dbms:\n    kind: postgresql\n    server: db.example\n    user: postgres\n    password: '${{FIXTURE_DB_PASSWORD}}'\n  databases:\n    prepare: ci_prepare\n    yaxunit: ci_yaxunit\n    va: ci_va\n  locks:\n    mode: local\n    root: '{locks}'\n    timeout: 1s"));
        std::fs::write(root.path().join("v8ci.yaml"), config).unwrap();
    }
    let cli = root
        .path()
        .join("tools")
        .join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
    std::fs::copy(assert_cmd::cargo::cargo_bin("v8-ci"), &cli).unwrap();
    let docker = root.path().join(if cfg!(windows) {
        "docker.exe"
    } else {
        "docker"
    });
    let source = root.path().join("fake-docker.rs");
    std::fs::write(&source, include_str!("fixtures/gui/fake-docker.rs")).unwrap();
    assert!(
        std::process::Command::new("rustc")
            .args(["--edition=2024", "-o"])
            .arg(&docker)
            .arg(source)
            .status()
            .unwrap()
            .success()
    );
    let slash = |path: &Path| path.to_string_lossy().replace('\\', "/");
    std::fs::write(root.path().join("policy.yaml"), format!(
        "allowed_env: [FIXTURE_DB_PASSWORD]\ncontinuation:\n  managed_state_roots: {{ default: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n",
        slash(&root.path().join("state")), slash(&root.path().join("exports")), slash(&root.path().join("locks")), slash(cli.parent().unwrap())
    )).unwrap();
    std::fs::write(root.path().join("context.json"), serde_json::to_vec(&serde_json::json!({
        "provider":"gitflic", "project":"https://gitflic.ru/company/gui-fixture", "pipeline_id":"42", "pipeline_number":"42", "logical_job_name":"test", "commit_sha":"0123456789abcdef", "ref_name":"develop", "ref_kind":"branch", "source":"push", "actor":"tester", "pipeline_url":"https://gitflic.ru/company/gui-fixture/pipeline/42"
    })).unwrap()).unwrap();
    let invoke = |args: &[&str]| {
        std::process::Command::new(&cli)
            .current_dir(root.path())
            .env("V8_CI_DOCKER", &docker)
            .env("FIXTURE_DB_PASSWORD", "fixture-secret")
            .args(["--gui-events", "--policy", "policy.yaml"])
            .args(args)
            .output()
            .unwrap()
    };
    let first = root
        .path()
        .join("exports/first")
        .to_string_lossy()
        .into_owned();
    let second = root
        .path()
        .join("exports/second")
        .to_string_lossy()
        .into_owned();
    let initial = invoke(&[
        "run",
        "ci",
        "--through",
        "v8.test.yaxunit",
        "--context",
        "context.json",
        "--handoff-out",
        &first,
        "--docker-context",
        "test-context",
        "--expected-docker-image-id",
        "sha256:original",
        "--expected-docker-endpoint",
        "npipe:////./pipe/test",
    ]);
    assert!(
        initial.status.success(),
        "{}",
        String::from_utf8_lossy(&initial.stderr)
    );
    let events = String::from_utf8(initial.stdout)
        .unwrap()
        .lines()
        .map(|line| serde_json::from_str::<serde_json::Value>(line).unwrap())
        .collect::<Vec<_>>();
    let run_id = events[0]["run_id"].as_str().unwrap();
    let run_root = std::path::PathBuf::from(events[0]["run_root"].as_str().unwrap());
    let manifest: serde_json::Value = serde_json::from_slice(
        &std::fs::read(root.path().join("exports/first/handoff.json")).unwrap(),
    )
    .unwrap();
    assert_eq!(manifest["docker_image_id"], "sha256:original");
    let observed_tree = || {
        let mut tree = tree_snapshot::snapshot(root.path());
        // Fake Docker instrumentation writes its own invocation log; project,
        // state, exports and all other files must remain byte-identical.
        tree.remove(Path::new("docker-calls.log"));
        tree
    };
    let before = observed_tree();
    let prior_calls = std::fs::read_to_string(root.path().join("docker-calls.log")).unwrap();
    let preflight = invoke(&[
        "validate",
        "--staged",
        "--handoff-in",
        &first,
        "--context",
        "context.json",
        "--through",
        "report.publish",
        "--handoff-out",
        &second,
        "--docker-context",
        "test-context",
        "--expected-docker-endpoint",
        "npipe:////./pipe/test",
    ]);
    assert!(
        preflight.status.success(),
        "{}",
        String::from_utf8_lossy(&preflight.stderr)
    );
    assert_eq!(observed_tree(), before);
    let calls = std::fs::read_to_string(root.path().join("docker-calls.log")).unwrap();
    assert!(
        !calls[prior_calls.len()..]
            .lines()
            .any(|line| line.contains(" run ") || line.contains(" create "))
    );
    let generation_before = std::fs::read(run_root.join("generation.json")).unwrap();
    let mut active: serde_json::Value = serde_json::from_slice(&generation_before).unwrap();
    active["state"] = serde_json::json!("executing");
    active["attempt_id"] = serde_json::json!(uuid::Uuid::new_v4());
    active["lease_deadline_unix_ms"] = serde_json::json!(
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_millis()
            + 60_000
    );
    std::fs::write(
        run_root.join("generation.json"),
        serde_json::to_vec(&active).unwrap(),
    )
    .unwrap();
    let active_tree = observed_tree();
    let blocked = invoke(&[
        "validate",
        "--staged",
        "--handoff-in",
        &first,
        "--context",
        "context.json",
        "--through",
        "report.publish",
        "--handoff-out",
        &second,
        "--docker-context",
        "test-context",
    ]);
    assert_eq!(
        blocked.status.code(),
        Some(3),
        "{}",
        String::from_utf8_lossy(&blocked.stderr)
    );
    assert!(String::from_utf8_lossy(&blocked.stderr).contains("lease"));
    assert_eq!(observed_tree(), active_tree);
    std::fs::write(run_root.join("generation.json"), &generation_before).unwrap();
    let before_cleanup_preflight = observed_tree();
    let cleanup_preflight = invoke(&[
        "validate",
        "--staged",
        "--through",
        "v8.cleanup",
        "--context",
        "context.json",
        "--docker-context",
        "test-context",
        "--expected-docker-endpoint",
        "npipe:////./pipe/test",
    ]);
    assert!(
        cleanup_preflight.status.success(),
        "{}",
        String::from_utf8_lossy(&cleanup_preflight.stderr)
    );
    assert_eq!(observed_tree(), before_cleanup_preflight);
    let wrong_image = invoke(&[
        "continue",
        "--handoff",
        &first,
        "--context",
        "context.json",
        "--through",
        "report.publish",
        "--handoff-out",
        &second,
        "--docker-context",
        "test-context",
        "--expected-docker-image-id",
        "sha256:other",
    ]);
    assert_eq!(wrong_image.status.code(), Some(3));
    assert_eq!(
        std::fs::read(run_root.join("generation.json")).unwrap(),
        generation_before,
        "Wrong image expectation must not claim or advance a handoff generation"
    );
    std::fs::write(root.path().join("image-id.txt"), "sha256:retagged").unwrap();
    let continued = invoke(&[
        "continue",
        "--handoff",
        &first,
        "--context",
        "context.json",
        "--through",
        "report.publish",
        "--handoff-out",
        &second,
        "--docker-context",
        "test-context",
        "--expected-docker-endpoint",
        "npipe:////./pipe/test",
    ]);
    assert!(
        continued.status.success(),
        "{}",
        String::from_utf8_lossy(&continued.stderr)
    );
    let third = root
        .path()
        .join("exports/third")
        .to_string_lossy()
        .into_owned();
    let stale_tree = observed_tree();
    let stale = invoke(&[
        "validate",
        "--staged",
        "--handoff-in",
        &first,
        "--context",
        "context.json",
        "--through",
        "report.publish",
        "--handoff-out",
        &third,
        "--docker-context",
        "test-context",
    ]);
    assert_eq!(
        stale.status.code(),
        Some(3),
        "{}",
        String::from_utf8_lossy(&stale.stderr)
    );
    assert!(String::from_utf8_lossy(&stale.stderr).contains("stale"));
    assert_eq!(observed_tree(), stale_tree);
    // Simulate a crash after writing the next handoff but before committing
    // its generation. Export recovery must not require a working executor.
    let ready_generation = std::fs::read(run_root.join("generation.json")).unwrap();
    let next_manifest: serde_json::Value = serde_json::from_slice(
        &std::fs::read(root.path().join("exports/second/handoff.json")).unwrap(),
    )
    .unwrap();
    let durable: serde_json::Value =
        serde_json::from_slice(&std::fs::read(run_root.join("run.json")).unwrap()).unwrap();
    let states: std::collections::BTreeMap<v8_ci::domain::StepId, v8_ci::domain::StepState> =
        serde_json::from_value(durable["states"].clone()).unwrap();
    use sha2::{Digest, Sha256};
    let digest = format!(
        "{:x}",
        Sha256::digest(
            serde_json::to_vec(&(states, v8_ci::domain::StepId::new("report.publish")),).unwrap()
        )
    );
    let mut pending: serde_json::Value = serde_json::from_slice(&ready_generation).unwrap();
    pending["generation"] = manifest["generation"].clone();
    pending["nonce"] = manifest["nonce"].clone();
    pending["state"] = serde_json::json!("handoff-pending");
    pending["attempt_id"] = serde_json::json!(uuid::Uuid::new_v4().to_string());
    pending["lease_deadline_unix_ms"] = serde_json::json!(0);
    pending["pending_export_sha256"] = serde_json::json!(digest);
    pending["pending_next_nonce"] = next_manifest["nonce"].clone();
    std::fs::write(
        run_root.join("generation.json"),
        serde_json::to_vec(&pending).unwrap(),
    )
    .unwrap();
    let disabled_docker = root.path().join("docker.disabled");
    std::fs::rename(&docker, &disabled_docker).unwrap();
    for output in [&second, &third] {
        let before = observed_tree();
        let recovered = invoke(&[
            "validate",
            "--staged",
            "--handoff-in",
            &first,
            "--context",
            "context.json",
            "--through",
            "report.publish",
            "--handoff-out",
            output,
            "--docker-context",
            "test-context",
            "--expected-docker-image-id",
            "sha256:original",
        ]);
        assert!(
            recovered.status.success(),
            "{}",
            String::from_utf8_lossy(&recovered.stderr)
        );
        assert_eq!(observed_tree(), before);
    }
    pending["pending_next_nonce"] = serde_json::json!(uuid::Uuid::new_v4().to_string());
    std::fs::write(
        run_root.join("generation.json"),
        serde_json::to_vec(&pending).unwrap(),
    )
    .unwrap();
    let before = observed_tree();
    let mismatched = invoke(&[
        "validate",
        "--staged",
        "--handoff-in",
        &first,
        "--context",
        "context.json",
        "--through",
        "report.publish",
        "--handoff-out",
        &second,
    ]);
    assert_eq!(mismatched.status.code(), Some(3));
    assert!(
        String::from_utf8_lossy(&mismatched.stderr).contains("existing recovered handoff differs")
    );
    assert_eq!(observed_tree(), before);
    std::fs::rename(&disabled_docker, &docker).unwrap();
    std::fs::write(run_root.join("generation.json"), ready_generation).unwrap();
    let trace = std::fs::read_to_string(root.path().join("docker-calls.log")).unwrap();
    assert!(
        trace
            .lines()
            .any(|line| line.contains("image inspect --format {{.Id}} sha256:original"))
    );
    let before = std::fs::read(run_root.join("run.json")).unwrap();
    std::fs::write(root.path().join("endpoint.txt"), "tcp://other-daemon:2375").unwrap();
    let rejected = invoke(&[
        "cleanup",
        "--run-id",
        run_id,
        "--docker-context",
        "test-context",
        "--expected-docker-endpoint",
        "npipe:////./pipe/test",
    ]);
    assert_eq!(
        rejected.status.code(),
        Some(3),
        "{}",
        String::from_utf8_lossy(&rejected.stderr)
    );
    assert_eq!(
        std::fs::read(run_root.join("run.json")).unwrap(),
        before,
        "Rejected cleanup must not alter run state"
    );
    std::fs::write(root.path().join("endpoint.txt"), "npipe:////./pipe/test").unwrap();
    let cleaned = invoke(&[
        "cleanup",
        "--run-id",
        run_id,
        "--docker-context",
        "test-context",
        "--expected-docker-endpoint",
        "npipe:////./pipe/test",
    ]);
    // Manual cleanup abandons an unfinished pipeline, whose established exit
    // status is cancelled; successful resource release is recorded separately.
    assert_eq!(
        cleaned.status.code(),
        Some(130),
        "{}",
        String::from_utf8_lossy(&cleaned.stderr)
    );
    let record: serde_json::Value =
        serde_json::from_slice(&std::fs::read(run_root.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["terminal_exit"], "cancelled");
    assert_eq!(record["reservation"]["released"], true);
    assert_eq!(record["cleanup"]["remaining"], serde_json::json!([]));
}
impl Port {
    fn new(outputs: impl IntoIterator<Item = &'static str>) -> Self {
        Self {
            results: Mutex::new(outputs.into_iter().collect()),
            requests: Mutex::new(vec![]),
        }
    }
}
#[async_trait]
impl ProcessPort for Port {
    async fn run(
        &self,
        request: ProcessRequest,
        _: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        self.requests.lock().unwrap().push(request);
        let text = self
            .results
            .lock()
            .unwrap()
            .pop_front()
            .expect("unexpected Docker invocation");
        Ok(ProcessOutput {
            status: ProcessStatus::Exited(0),
            stdout: CapturedOutput {
                text: text.into(),
                truncated: false,
            },
            stderr: CapturedOutput::default(),
            duration: std::time::Duration::ZERO,
        })
    }
}

#[tokio::test]
async fn changed_tag_fails_before_container() {
    let port = Port::new(["npipe:////./pipe/test", "sha256:changed"]);
    let result = resolve_docker_identity(
        &port,
        Path::new("docker"),
        Path::new("."),
        Some("test-context"),
        "registry.example/app:latest",
        Some("sha256:original"),
        Some("npipe:////./pipe/test"),
        CancellationToken::new(),
    )
    .await;
    assert!(matches!(result, Err(ExecutorError::DockerImageMismatch)));
    let requests = port.requests.lock().unwrap();
    assert_eq!(requests.len(), 2);
    for request in requests.iter() {
        assert_eq!(request.args[0], "--context");
        assert_eq!(request.args[1], "test-context");
        assert!(
            !request
                .args
                .iter()
                .any(|arg| arg == "run" || arg == "create")
        );
        assert!(request.env.is_empty());
        let config = request
            .args
            .windows(2)
            .find(|pair| pair[0] == "--config")
            .expect("Docker must use the trusted absolute client config even with cleared env");
        assert!(Path::new(&config[1]).is_absolute());
    }
}

#[tokio::test]
async fn same_context_and_image_changed_endpoint_fails_before_probe() {
    let port = Port::new(["tcp://other-host:2376"]);
    let result = resolve_docker_identity(
        &port,
        Path::new("docker"),
        Path::new("."),
        Some("test-context"),
        "registry.example/app:latest",
        Some("sha256:original"),
        Some("npipe:////./pipe/test"),
        CancellationToken::new(),
    )
    .await;
    assert!(matches!(result, Err(ExecutorError::DockerEndpointMismatch)));
    assert_eq!(port.requests.lock().unwrap().len(), 1);
}

#[tokio::test]
async fn identity_pins_explicit_context_endpoint_and_image() {
    let port = Port::new(["npipe:////./pipe/test\n", "sha256:original\n"]);
    let identity = resolve_docker_identity(
        &port,
        Path::new("docker"),
        Path::new("."),
        Some("test-context"),
        "registry.example/app:latest",
        Some("sha256:original"),
        Some("npipe:////./pipe/test"),
        CancellationToken::new(),
    )
    .await
    .unwrap();
    assert_eq!(identity.context, "test-context");
    assert_eq!(identity.endpoint, "npipe:////./pipe/test");
    assert_eq!(identity.image_id, "sha256:original");
}

#[test]
fn snapshot_fingerprint_covers_docker_identity_and_legacy_omits_it() {
    use v8_ci::config::CanonicalConfigSnapshot;
    use v8_ci::executor::DockerIdentity;
    let root = tempfile::tempdir().unwrap();
    let mut snapshot = CanonicalConfigSnapshot::new(
        2,
        root.path().to_owned(),
        None,
        "ci".into(),
        serde_json::json!({}),
        [],
        [],
    )
    .unwrap();
    let legacy = serde_json::to_value(&snapshot).unwrap();
    assert!(legacy.get("docker_identity").is_none());
    let legacy_hash = snapshot.fingerprint();
    let restored: CanonicalConfigSnapshot = serde_json::from_value(legacy).unwrap();
    assert_eq!(restored.fingerprint(), legacy_hash);
    assert!(restored.docker_identity.is_none());
    snapshot.docker_identity = Some(DockerIdentity {
        context: "test-context".into(),
        endpoint: "npipe:////./pipe/test".into(),
        image_id: "sha256:original".into(),
    });
    let pinned_hash = snapshot.fingerprint();
    assert_ne!(legacy_hash, pinned_hash);
    snapshot.docker_identity.as_mut().unwrap().image_id = "sha256:changed".into();
    assert_ne!(snapshot.fingerprint(), pinned_hash);
}

#[test]
fn continue_rejects_missing_or_changed_image_id() {
    use v8_ci::executor::{DockerExecutionOptions, DockerIdentity};
    let options = DockerExecutionOptions::default();
    assert!(matches!(
        options.pin_continuation(None),
        Err(ExecutorError::MissingDockerIdentity)
    ));
    let original = DockerIdentity {
        context: "source-context".into(),
        endpoint: "tcp://source:2376".into(),
        image_id: "sha256:original".into(),
    };
    let receiving = DockerExecutionOptions {
        context: Some("receiver-context".into()),
        expected_image_id: None,
        expected_endpoint: Some("tcp://receiver:2376".into()),
    };
    let pinned = receiving.pin_continuation(Some(&original)).unwrap();
    assert_eq!(pinned.expected_image_id.as_deref(), Some("sha256:original"));
    assert_eq!(pinned.context.as_deref(), Some("receiver-context"));
    assert_eq!(
        pinned.expected_endpoint.as_deref(),
        Some("tcp://receiver:2376")
    );
    let changed = DockerExecutionOptions {
        expected_image_id: Some("sha256:changed".into()),
        ..receiving
    };
    assert!(matches!(
        changed.pin_continuation(Some(&original)),
        Err(ExecutorError::DockerImageMismatch)
    ));
}

#[test]
fn cleanup_pins_saved_context_and_endpoint() {
    use v8_ci::executor::{DockerExecutionOptions, DockerIdentity};
    let original = DockerIdentity {
        context: "source-context".into(),
        endpoint: "tcp://source:2376".into(),
        image_id: "sha256:original".into(),
    };
    let options = DockerExecutionOptions::default()
        .pin_cleanup(Some(&original))
        .unwrap();
    assert_eq!(options.context.as_deref(), Some("source-context"));
    assert_eq!(
        options.expected_endpoint.as_deref(),
        Some("tcp://source:2376")
    );
    assert!(matches!(
        DockerExecutionOptions {
            expected_endpoint: Some("tcp://changed:2376".into()),
            ..Default::default()
        }
        .pin_cleanup(Some(&original)),
        Err(ExecutorError::DockerEndpointMismatch)
    ));
    assert!(matches!(
        DockerExecutionOptions::default().pin_cleanup(None),
        Err(ExecutorError::MissingDockerIdentity)
    ));
}

#[test]
fn cli_docker_options_cover_execution_commands_only() {
    use clap::Parser;
    for args in [
        vec!["validate"],
        vec!["run"],
        vec!["continue", "--through", "v8.cleanup"],
        vec![
            "cleanup",
            "--run-id",
            "9f7c63e6-1838-42f7-8db5-cd52b040301a",
        ],
    ] {
        let mut invocation = vec!["v8-ci"];
        invocation.extend(args);
        invocation.extend([
            "--docker-context",
            "test-context",
            "--expected-docker-endpoint",
            "tcp://host:2376",
        ]);
        let cli = v8_ci::cli::Cli::try_parse_from(invocation).unwrap();
        let options = cli.docker_options();
        assert_eq!(options.context.as_deref(), Some("test-context"));
        assert_eq!(
            options.expected_endpoint.as_deref(),
            Some("tcp://host:2376")
        );
    }
    assert!(
        v8_ci::cli::Cli::try_parse_from(["v8-ci", "plan", "ci", "--docker-context", "test"])
            .is_err()
    );
    assert!(
        v8_ci::cli::Cli::try_parse_from([
            "v8-ci",
            "cleanup",
            "--run-id",
            "9f7c63e6-1838-42f7-8db5-cd52b040301a",
            "--expected-docker-image-id",
            "sha256:original"
        ])
        .is_err()
    );
}

#[test]
fn real_validate_checks_endpoint_before_probe_and_uses_context() {
    let root = tempfile::tempdir().unwrap();
    std::fs::write(
        root.path().join("v8project.yaml"),
        "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\n",
    )
    .unwrap();
    std::fs::write(root.path().join("v8ci.yaml"), "version: 1\nexecutor:\n  type: docker\n  image: fake-image\ninfobase:\n  type: file\n  seed: image:/seed/base.1cd\npipelines: {}\n").unwrap();
    let source = root.path().join("fake-docker.rs");
    std::fs::write(&source, include_str!("fixtures/gui/fake-docker.rs")).unwrap();
    let docker = root.path().join(if cfg!(windows) {
        "docker.exe"
    } else {
        "docker"
    });
    assert!(
        std::process::Command::new("rustc")
            .args(["--edition=2024", "-o"])
            .arg(&docker)
            .arg(&source)
            .status()
            .unwrap()
            .success()
    );
    std::fs::write(root.path().join("endpoint.txt"), "tcp://changed:2376").unwrap();
    let output = assert_cmd::Command::cargo_bin("v8-ci")
        .unwrap()
        .current_dir(root.path())
        .env("V8_CI_DOCKER", &docker)
        .args([
            "validate",
            "--docker-context",
            "test-context",
            "--expected-docker-image-id",
            "sha256:original",
            "--expected-docker-endpoint",
            "npipe:////./pipe/test",
        ])
        .output()
        .unwrap();
    assert_eq!(output.status.code(), Some(3));
    let calls = std::fs::read_to_string(root.path().join("docker-calls.log")).unwrap();
    assert!(
        calls
            .lines()
            .all(|call| call.starts_with("--context test-context "))
    );
    assert!(
        !calls.contains(" run "),
        "no probe on a changed daemon: {calls}"
    );
    std::fs::write(root.path().join("endpoint.txt"), "npipe:////./pipe/test").unwrap();
    std::fs::write(root.path().join("docker-calls.log"), "").unwrap();
    assert_cmd::Command::cargo_bin("v8-ci")
        .unwrap()
        .current_dir(root.path())
        .env("V8_CI_DOCKER", &docker)
        .args([
            "validate",
            "--docker-context",
            "test-context",
            "--expected-docker-image-id",
            "sha256:original",
            "--expected-docker-endpoint",
            "npipe:////./pipe/test",
        ])
        .assert()
        .success();
    let calls = std::fs::read_to_string(root.path().join("docker-calls.log")).unwrap();
    assert!(
        calls
            .lines()
            .all(|call| call.starts_with("--context test-context "))
    );
    assert!(calls.contains(" run "));
    assert!(!root.path().join("build").exists());
}
