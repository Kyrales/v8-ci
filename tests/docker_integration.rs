#![cfg(feature = "docker-integration")]

use camino::Utf8PathBuf;
use std::collections::{BTreeMap, BTreeSet};
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;
use tempfile::TempDir;
use tokio_util::sync::CancellationToken;
use v8_ci::config::{DockerExecutorConfig, HostPolicy, MountRequest, RedactionSet, SecretString};
use v8_ci::executor::{
    DockerExecutor, ExecutionId, ExecutorCommand, ExecutorError, ExecutorLayout,
};
use v8_ci::process::{ProcessError, ProcessSensitivity, ProcessStatus, SystemProcessPort};

#[tokio::test]
async fn real_docker_lifecycle_without_1c() {
    let Some(docker) = find_docker() else {
        eprintln!("Docker contour unavailable: docker CLI was not found");
        return;
    };
    if !Command::new(&docker)
        .args(["version", "--format", "{{.Server.Version}}"])
        .output()
        .is_ok_and(|output| output.status.success())
    {
        eprintln!("Docker contour unavailable: daemon did not answer");
        return;
    }
    let Some(image) = std::env::var_os("V8_CI_DOCKER_TEST_IMAGE") else {
        eprintln!("Docker contour unavailable: V8_CI_DOCKER_TEST_IMAGE is not configured");
        return;
    };
    let image = image.to_string_lossy().into_owned();
    assert!(
        image.contains("@sha256:"),
        "V8_CI_DOCKER_TEST_IMAGE must be pinned by digest"
    );
    if !Command::new(&docker)
        .args(["image", "inspect", &image])
        .output()
        .is_ok_and(|output| output.status.success())
    {
        eprintln!("Docker contour unavailable: configured pinned image is not present locally");
        return;
    }

    let temp = TempDir::new().expect("integration temp dir");
    let project = temp.path().join("project");
    let run_root = temp.path().join("run");
    std::fs::create_dir(&project).expect("project root");
    std::fs::create_dir(&run_root).expect("run root");
    std::fs::write(project.join("marker"), "read-only").expect("project marker");
    let runner = temp.path().join("v8-runner");
    std::fs::write(
        &runner,
        b"#!/bin/sh\nprintf '%s\\n' '{\"ok\":true,\"command\":\"version\",\"duration_ms\":1,\"data\":{\"name\":\"v8-runner\",\"version\":\"0.11.2\"},\"warnings\":[],\"steps\":[],\"error\":null}'\n",
    )
    .expect("runner probe script");
    make_executable(&runner);

    let run_id = format!("docker-integration-{}", std::process::id());
    let config = DockerExecutorConfig {
        image,
        env: BTreeMap::from([(
            "V8_CI_ALLOWED".to_owned(),
            SecretString::new("allowed-value"),
        )]),
        extra_hosts: BTreeMap::new(),
        mounts: vec![MountRequest {
            source: runner.clone(),
            target: Utf8PathBuf::from("/usr/local/bin/v8-runner"),
            read_only: true,
        }],
    };
    let policy = HostPolicy {
        allowed_env: BTreeSet::from(["V8_CI_ALLOWED".to_owned()]),
        mount_roots: vec![temp.path().to_path_buf()],
        approved_shared_lock_roots: BTreeSet::new(),
        continuation: Default::default(),
    };
    let layout = ExecutorLayout {
        project_root: project.clone(),
        run_root: run_root.clone(),
        docker_executable: docker.clone(),
        runner_executable: runner,
        run_id: run_id.clone(),
    };
    let port = SystemProcessPort::new();
    let executor = DockerExecutor::prepare(config, policy, layout, &port, CancellationToken::new())
        .await
        .expect("prepare pinned Docker executor");
    assert!(
        executor
            .identity()
            .image_id
            .as_deref()
            .is_some_and(|id| id.starts_with("sha256:"))
    );

    assert_eq!(
        run(
            &executor,
            "/usr/bin/test",
            ["-r", "/workspace/marker"],
            "read"
        )
        .await,
        ProcessStatus::Exited(0)
    );
    assert_ne!(
        run(&executor, "/bin/touch", ["/workspace/denied"], "ro").await,
        ProcessStatus::Exited(0)
    );
    assert_eq!(
        run(&executor, "/bin/touch", ["/v8-ci-run/writable"], "rw").await,
        ProcessStatus::Exited(0)
    );
    assert!(run_root.join("writable").is_file());
    let environment = executor
        .run(
            command("/usr/bin/env", std::iter::empty::<&str>(), "env"),
            CancellationToken::new(),
        )
        .await
        .expect("environment probe");
    assert!(environment.stdout.text.contains("V8_CI_ALLOWED=[REDACTED]"));

    let mut hanging = command("/bin/sleep", ["30"], "timeout");
    hanging.timeout = Duration::from_millis(250);
    assert!(matches!(
        executor.run(hanging, CancellationToken::new()).await,
        Err(ExecutorError::Process(ProcessError::Timeout))
    ));
    let leftovers = Command::new(&docker)
        .args([
            "ps",
            "-a",
            "--filter",
            &format!("label=v8-ci.run={run_id}"),
            "--format",
            "{{.ID}}",
        ])
        .output()
        .expect("list integration containers");
    assert!(leftovers.status.success());
    assert!(leftovers.stdout.is_empty());
}

async fn run<const N: usize>(
    executor: &DockerExecutor<'_>,
    executable: &str,
    args: [&str; N],
    step: &str,
) -> ProcessStatus {
    executor
        .run(command(executable, args, step), CancellationToken::new())
        .await
        .expect("Docker integration command")
        .status
}

fn command(
    executable: &str,
    args: impl IntoIterator<Item = impl Into<OsString>>,
    step: &str,
) -> ExecutorCommand {
    ExecutorCommand {
        executable: PathBuf::from(executable),
        args: args.into_iter().map(Into::into).collect(),
        cwd: PathBuf::from("."),
        env: BTreeMap::new(),
        timeout: Duration::from_secs(10),
        sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
        id: ExecutionId::new(step, 1),
        log: None,
    }
}

fn find_docker() -> Option<PathBuf> {
    let locator = if cfg!(windows) { "where.exe" } else { "which" };
    Command::new(locator)
        .arg("docker")
        .output()
        .ok()
        .filter(|output| output.status.success())
        .and_then(|output| {
            String::from_utf8(output.stdout)
                .ok()?
                .lines()
                .next()
                .map(str::trim)
                .map(PathBuf::from)
        })
        .and_then(|path| path.canonicalize().ok())
}

#[cfg(unix)]
fn make_executable(path: &Path) {
    use std::os::unix::fs::PermissionsExt;
    let mut permissions = std::fs::metadata(path)
        .expect("runner metadata")
        .permissions();
    permissions.set_mode(0o755);
    std::fs::set_permissions(path, permissions).expect("runner executable mode");
}

#[cfg(windows)]
fn make_executable(_path: &Path) {}
