use std::{fs, process::Command};

#[test]
fn direct_ssh_json_and_managed_flags_work_through_real_cli_without_relaxing_yaml() {
    let root = tempfile::tempdir().unwrap();
    let fake = root.path().join(if cfg!(windows) {
        "docker.exe"
    } else {
        "docker"
    });
    let source = root.path().join("docker.rs");
    fs::write(&source, r#"fn main() { if std::env::args().any(|arg| arg == "image") { println!("sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"); } else { println!("unix:///fixture"); } }"#).unwrap();
    assert!(
        Command::new("rustc")
            .arg(&source)
            .arg("-o")
            .arg(&fake)
            .status()
            .unwrap()
            .success()
    );
    fs::write(
        root.path().join("sonar-project.properties"),
        "sonar.projectKey=test\n",
    )
    .unwrap();
    let config = root.path().join("v8ci.yaml.direct.json");
    fs::write(&config, serde_json::to_vec(&serde_json::json!({
        "version": 2, "executor": {"type": "local"}, "default_pipeline": "scan", "pipelines": {"scan": ["sonar.scan"]},
        "sonar": {"server_url": "http://sonar:9000", "scanner": {"image": "sonarsource/sonar-scanner-cli:latest", "context": "wrong-local-context", "transport": "copy"}}
    })).unwrap()).unwrap();
    let policy = root.path().join("policy.json");
    fs::write(
        &policy,
        serde_json::to_vec(
            &serde_json::json!({"allowed_env": ["SONAR_TOKEN"], "mount_roots": [root.path()]}),
        )
        .unwrap(),
    )
    .unwrap();
    let invoke = |managed: bool, id: &str| {
        let mut command = Command::new(env!("CARGO_BIN_EXE_v8-ci"));
        command
            .env("V8_CI_DOCKER", &fake)
            .env("SONAR_TOKEN", "test-token")
            .arg("--config")
            .arg(&config)
            .arg("--policy")
            .arg(&policy)
            .arg("validate")
            .args([
                "--sonar-docker-context",
                "default",
                "--expected-sonar-docker-endpoint",
                "unix:///fixture",
                "--expected-sonar-docker-image-id",
                id,
            ]);
        if managed {
            command.args([
                "--managed-sonar-scanner-image",
                "sonarsource/sonar-scanner-cli:latest",
            ]);
        }
        command.output().unwrap()
    };
    let id = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    let success = invoke(true, id);
    assert!(
        success.status.success(),
        "{}",
        String::from_utf8_lossy(&success.stderr)
    );
    let ordinary = invoke(false, id);
    assert!(!ordinary.status.success());
    assert!(String::from_utf8_lossy(&ordinary.stderr).contains("pinned"));
    assert!(
        !invoke(
            true,
            "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        )
        .status
        .success()
    );
}
