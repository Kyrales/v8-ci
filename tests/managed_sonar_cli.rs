use std::{fs, process::Command};

#[test]
fn configured_and_managed_scanners_verify_the_expected_image_id() {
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
        "sonar": {"server_url": "http://sonar:9000", "scanner": {"image": "sonarsource/sonar-scanner-cli:latest", "context": "default", "transport": "copy"}}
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
    assert!(
        ordinary.status.success(),
        "{}",
        String::from_utf8_lossy(&ordinary.stderr)
    );
    for managed in [false, true] {
        assert!(
            !invoke(
                managed,
                "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
            ).status.success(),
            "scanner accepted a different image ID with managed={managed}"
        );
    }
}
