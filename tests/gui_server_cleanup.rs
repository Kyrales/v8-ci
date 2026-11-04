use std::{
    io::Write,
    path::PathBuf,
    process::{Command, Stdio},
};

struct Fixture {
    root: tempfile::TempDir,
    cli: PathBuf,
    docker: PathBuf,
    run_id: String,
    run_root: PathBuf,
}
impl Fixture {
    fn prepared() -> Self {
        Self::prepared_mode(false)
    }
    fn prepared_mode(ordinary: bool) -> Self {
        let root = tempfile::tempdir().unwrap();
        for name in ["state", "exports", "locks", "tools"] {
            std::fs::create_dir(root.path().join(name)).unwrap();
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
            Command::new("rustc")
                .args(["--edition=2024", "-o"])
                .arg(&docker)
                .arg(source)
                .status()
                .unwrap()
                .success()
        );
        std::fs::write(
            root.path().join("v8project.yaml"),
            "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\n",
        )
        .unwrap();
        let slash = |path: &std::path::Path| path.to_string_lossy().replace('\\', "/");
        std::fs::write(root.path().join("policy.yaml"), format!(
            "allowed_env: [PG_PASSWORD]\ncontinuation:\n  managed_state_roots: {{ default: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n",
            slash(&root.path().join("state")), slash(&root.path().join("exports")), slash(&root.path().join("locks")), slash(cli.parent().unwrap()),
        )).unwrap();
        std::fs::write(root.path().join("v8ci.yaml"), serde_json::to_vec(&serde_json::json!({
            "version": 2, "default_pipeline": "ci", "executor": {"type":"docker", "image":"fake-image"},
            "infobase": {"type":"server", "seed":"image:/seed/base.dt", "server":"cluster.example", "user":"Admin",
                "dbms":{"kind":"postgresql", "server":"db.example", "user":"postgres", "password":"${PG_PASSWORD}"},
                "databases":{"prepare":"ci_prepare", "yaxunit":"ci_yaxunit", "va":"ci_va"},
                "locks":{"mode":"local", "root":slash(&root.path().join("locks")), "timeout":"1s"}},
            "cleanup":{"enabled":true}, "pipelines":{"ci":["v8.prepare", "v8.cleanup"]}
        })).unwrap()).unwrap();
        std::fs::write(root.path().join("context.json"), serde_json::to_vec(&serde_json::json!({
            "provider":"gitflic", "project":"https://gitflic.ru/company/gui-server", "pipeline_id":"42",
            "logical_job_name":"prepare", "commit_sha":"0123456789abcdef", "ref_name":"develop", "ref_kind":"branch"
        })).unwrap()).unwrap();
        let mut fixture = Self {
            root,
            cli,
            docker,
            run_id: String::new(),
            run_root: PathBuf::new(),
        };
        let mut command = fixture.command();
        if ordinary {
            command.args([
                "run",
                "ci",
                "--only-stage",
                "v8.prepare",
                "--docker-context",
                "test-context",
            ]);
        } else {
            command
                .args([
                    "run",
                    "ci",
                    "--through",
                    "v8.prepare",
                    "--context",
                    "context.json",
                    "--docker-context",
                    "test-context",
                ])
                .arg("--handoff-out")
                .arg(fixture.root.path().join("exports/first"));
        }
        let output = command.output().unwrap();
        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
        let events: Vec<serde_json::Value> = String::from_utf8(output.stdout)
            .unwrap()
            .lines()
            .map(|line| serde_json::from_str(line).unwrap())
            .collect();
        fixture.run_id = events[0]["run_id"].as_str().unwrap().into();
        fixture.run_root = events[0]["run_root"].as_str().unwrap().into();
        let mut paths = vec![fixture.run_root.join("run.json")];
        if !ordinary {
            paths.push(fixture.run_root.join("config.snapshot.json"));
            paths.push(fixture.root.path().join("exports/first/handoff.json"));
        }
        for path in paths {
            assert!(
                !std::fs::read_to_string(path)
                    .unwrap()
                    .contains("server-secret-canary")
            );
        }
        assert!(!String::from_utf8_lossy(&output.stderr).contains("server-secret-canary"));
        if !ordinary {
            // Durable barrier models a host crash while sessions were denied.
            let record_path = fixture.run_root.join("run.json");
            let mut record: serde_json::Value =
                serde_json::from_slice(&std::fs::read(&record_path).unwrap()).unwrap();
            record["server_barrier"] = serde_json::json!({
                "reference":"ci_prepare", "destination":fixture.run_root.join("prepared/pending.dt"), "phase":"denied"
            });
            std::fs::write(record_path, serde_json::to_vec(&record).unwrap()).unwrap();
        }
        std::fs::write(fixture.root.path().join("image-id.txt"), "sha256:retagged").unwrap();
        std::fs::write(fixture.root.path().join("docker-calls.log"), "").unwrap();
        fixture
    }
    fn command(&self) -> Command {
        let mut command = Command::new(&self.cli);
        command
            .current_dir(self.root.path())
            .env("V8_CI_DOCKER", &self.docker)
            .env("V8_CI_RAC", "rac")
            .env("V8_CI_DESIGNER", "1cv8")
            .env("PG_PASSWORD", "server-secret-canary")
            .args(["--gui-events", "--policy", "policy.yaml"]);
        command
    }
}

#[test]
fn literal_cleanup_rejects_executor_drift_and_preserves_original_docker_target() {
    let fixture = Fixture::prepared_mode(true);
    let state_path = fixture.run_root.join("run.json");
    let mut record: serde_json::Value =
        serde_json::from_slice(&std::fs::read(&state_path).unwrap()).unwrap();
    record["cleanup_access"] = serde_json::Value::Null;
    std::fs::write(&state_path, serde_json::to_vec(&record).unwrap()).unwrap();
    let config_path = fixture.root.path().join("v8ci.yaml");
    let mut config: serde_json::Value =
        serde_json::from_slice(&std::fs::read(&config_path).unwrap()).unwrap();
    config["infobase"]["dbms"]["password"] = "server-secret-canary".into();
    let original_executor = config["executor"].clone();
    config["executor"] = serde_json::json!({"type":"local"});
    std::fs::write(&config_path, serde_json::to_vec(&config).unwrap()).unwrap();
    std::fs::write(fixture.root.path().join("docker-calls.log"), "").unwrap();
    let refused = fixture
        .command()
        .args(["cleanup", "--local", "--run-id", &fixture.run_id])
        .output()
        .unwrap();
    assert!(!refused.status.success());
    assert!(
        String::from_utf8_lossy(&refused.stderr).contains("Ресурсы сохранены"),
        "{}",
        String::from_utf8_lossy(&refused.stderr)
    );
    assert!(fixture.run_root.join("prepared/prepared.dt").exists());
    assert!(
        std::fs::read_to_string(fixture.root.path().join("docker-calls.log"))
            .unwrap()
            .is_empty()
    );
    config["executor"] = original_executor;
    config["executor"]["extra_hosts"] = serde_json::json!({"cluster.example":"203.0.113.99"});
    std::fs::write(&config_path, serde_json::to_vec(&config).unwrap()).unwrap();
    let cleaned = fixture
        .command()
        .args(["cleanup", "--local", "--run-id", &fixture.run_id])
        .output()
        .unwrap();
    assert!(
        cleaned.status.success(),
        "{}",
        String::from_utf8_lossy(&cleaned.stderr)
    );
    assert!(!fixture.run_root.join("prepared/prepared.dt").exists());
    assert!(
        !std::fs::read_to_string(fixture.root.path().join("docker-calls.log"))
            .unwrap()
            .contains("203.0.113.99")
    );
    assert!(
        !std::fs::read_to_string(state_path)
            .unwrap()
            .contains("server-secret-canary")
    );
}

#[test]
fn ordinary_docker_subset_retains_and_reopens_original_server_resources() {
    let fixture = Fixture::prepared_mode(true);
    let state_path = fixture.run_root.join("run.json");
    let before: serde_json::Value =
        serde_json::from_slice(&std::fs::read(&state_path).unwrap()).unwrap();
    assert_eq!(before["lifecycle"]["phase"], "terminal");
    assert_eq!(before["lifecycle"]["retained"], true);
    assert_eq!(
        before["selection"]["ids"],
        serde_json::json!(["v8.prepare"])
    );
    assert_eq!(before["server_resources"]["released"], false);
    let payload = fixture.run_root.join("prepared/prepared.dt");
    let original_payload = std::fs::read(&payload).unwrap();
    assert!(!original_payload.is_empty());
    let result_file = fixture.run_root.join("results/acceptance-marker.txt");
    std::fs::write(&result_file, b"keep results").unwrap();
    let config_path = fixture.root.path().join("v8ci.yaml");
    let changed = std::fs::read_to_string(&config_path)
        .unwrap()
        .replace("ci_prepare", "foreign_prepare");
    std::fs::write(config_path, changed).unwrap();
    for _ in 0..2 {
        let output = fixture
            .command()
            .args(["cleanup", "--local", "--run-id", &fixture.run_id])
            .output()
            .unwrap();
        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
    }
    assert!(!payload.exists());
    assert_eq!(std::fs::read(result_file).unwrap(), b"keep results");
    let after: serde_json::Value =
        serde_json::from_slice(&std::fs::read(state_path).unwrap()).unwrap();
    assert_eq!(after["server_resources"]["released"], true);
    let trace = std::fs::read_to_string(fixture.root.path().join("docker-calls.log")).unwrap();
    assert!(trace.contains("sha256:original"));
    assert!(trace.contains("test-context"));
    assert!(!trace.contains("foreign_prepare"));
    assert!(!trace.contains("infobase drop"));
}

#[test]
fn server_cleanup_after_retag_uses_original_image() {
    let fixture = Fixture::prepared();
    let output = fixture
        .command()
        .args(["cleanup", "--run-id", &fixture.run_id])
        .output()
        .unwrap();
    assert_eq!(
        output.status.code(),
        Some(130),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let trace = std::fs::read_to_string(fixture.root.path().join("docker-calls.log")).unwrap();
    assert!(trace.contains("image inspect --format {{.Id}} sha256:original"));
    assert!(!trace.contains("fake-image"));
    assert!(trace.contains("--sessions-deny=off"));
    let record: serde_json::Value =
        serde_json::from_slice(&std::fs::read(fixture.run_root.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["reservation"]["released"], true);
    assert!(record["server_barrier"].is_null());
    assert_eq!(record["cleanup"]["remaining"], serde_json::json!([]));
    assert!(!String::from_utf8_lossy(&output.stdout).contains("server-secret-canary"));
}

#[test]
fn cancelled_server_cleanup_is_retryable_and_returns_130() {
    let fixture = Fixture::prepared();
    std::fs::write(fixture.root.path().join("hang-version"), "hold").unwrap();
    let mut child = fixture
        .command()
        .args(["--gui-control", "cleanup", "--run-id", &fixture.run_id])
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .unwrap();
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(15);
    while !fixture.root.path().join("version-ready").exists() {
        if std::time::Instant::now() >= deadline {
            let _ = child.kill();
            let _ = child.wait();
            panic!("cleanup probe did not start");
        }
        assert!(
            child.try_wait().unwrap().is_none(),
            "cleanup exited before probe"
        );
        std::thread::sleep(std::time::Duration::from_millis(20));
    }
    child
        .stdin
        .as_mut()
        .unwrap()
        .write_all(b"{\"protocol\":1,\"command\":\"cancel\"}\n")
        .unwrap();
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(15);
    while child.try_wait().unwrap().is_none() {
        if std::time::Instant::now() >= deadline {
            let _ = child.kill();
            let _ = child.wait();
            panic!("cancelled cleanup did not finish");
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    }
    let output = child.wait_with_output().unwrap();
    assert_eq!(
        output.status.code(),
        Some(130),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let events: Vec<serde_json::Value> = String::from_utf8(output.stdout)
        .unwrap()
        .lines()
        .map(|line| serde_json::from_str(line).unwrap())
        .collect();
    assert_eq!(events.last().unwrap()["exit_code"], 130);
    assert_eq!(events.last().unwrap()["run_id"], fixture.run_id);
    let record: serde_json::Value =
        serde_json::from_slice(&std::fs::read(fixture.run_root.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["server_barrier"]["reference"], "ci_prepare");
    assert_eq!(record["server_barrier"]["phase"], "denied");
    assert_eq!(record["reservation"]["released"], false);
    assert!(
        std::fs::read_dir(fixture.root.path())
            .unwrap()
            .all(|entry| entry
                .unwrap()
                .path()
                .extension()
                .is_none_or(|extension| extension != "ownership"))
    );
    std::fs::write(fixture.root.path().join("docker-calls.log"), "").unwrap();
    std::fs::remove_file(fixture.root.path().join("hang-version")).unwrap();
    let retried = fixture
        .command()
        .args(["cleanup", "--run-id", &fixture.run_id])
        .output()
        .unwrap();
    assert_eq!(
        retried.status.code(),
        Some(130),
        "{}",
        String::from_utf8_lossy(&retried.stderr)
    );
    let record: serde_json::Value =
        serde_json::from_slice(&std::fs::read(fixture.run_root.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["reservation"]["released"], true);
    assert!(record["server_barrier"].is_null());
    let trace = std::fs::read_to_string(fixture.root.path().join("docker-calls.log")).unwrap();
    assert!(trace.contains("--sessions-deny=off"));
    assert!(trace.contains("--infobase=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
    assert!(trace.contains("image inspect --format {{.Id}} sha256:original"));
    assert!(!trace.contains("fake-image"));
}
